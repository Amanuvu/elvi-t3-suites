# -*- coding: utf-8 -*-
"""本地嵌入服务（bge-m3-int8 ONNX）。

给 Elvi.QQSuite 的记忆检索提供真正的语义向量，替代原来的特征哈希。
零依赖联网：只用到本机已有的 onnxruntime + tokenizers + 模型文件。

用法:
    python embed-server.py [--port 18778]

接口:
    GET  /health           -> {"ok": true, "dim": 1024, "model": "bge-m3-int8"}
    POST /embed            -> 请求 {"texts": ["a","b"]} 或 {"text": "a"}
                              返回 {"dim": 1024, "vectors": [[...],[...]]}
"""
import argparse
import json
import os
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import numpy as np
import onnxruntime as ort
from tokenizers import Tokenizer

_ELVI_HOME = os.environ.get('ELVI_HOME', os.path.abspath(os.path.join(os.path.dirname(__file__), '..')))
DEFAULT_MODEL = os.environ.get('ELVI_EMBED_MODEL', os.path.join(_ELVI_HOME, 'Runtime', 'Embed', 'bge-m3-int8.onnx'))
DEFAULT_TOKENIZER = os.environ.get('ELVI_EMBED_TOKENIZER', os.path.join(_ELVI_HOME, 'Runtime', 'Embed', 'tokenizer.json'))

MAX_TOKENS = 512
_tokenizer = None
_session = None
_input_names = []
_dim = 0
_ready_at = 0.0
_lock = threading.Lock()
_debug_log = os.environ.get('EMBED_DEBUG_LOG', '')
_debug_log_lock = threading.Lock()


def load(model_path, tokenizer_path):
    global _tokenizer, _session, _input_names, _dim, _ready_at
    t0 = time.time()
    _tokenizer = Tokenizer.from_file(tokenizer_path)
    _tokenizer.enable_truncation(max_length=MAX_TOKENS)
    so = ort.SessionOptions()
    so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    so.intra_op_num_threads = min(4, os.cpu_count() or 4)
    _session = ort.InferenceSession(model_path, sess_options=so, providers=['CPUExecutionProvider'])
    _input_names = [i.name for i in _session.get_inputs()]
    _dim = int(_session.get_outputs()[0].shape[-1])
    _ready_at = time.time() - t0


def embed(texts):
    if not texts:
        return []
    encs = [_tokenizer.encode(t if t else ' ') for t in texts]
    max_len = max(len(e.ids) for e in encs)
    ids = np.zeros((len(encs), max_len), dtype=np.int64)
    mask = np.zeros((len(encs), max_len), dtype=np.int64)
    for row, e in enumerate(encs):
        n = len(e.ids)
        ids[row, :n] = e.ids
        mask[row, :n] = 1
    feeds = {'input_ids': ids, 'attention_mask': mask}
    if 'token_type_ids' in _input_names:
        feeds['token_type_ids'] = np.zeros_like(ids)
    with _lock:
        hidden = _session.run(None, feeds)[0]
    vecs = hidden[:, 0, :].astype(np.float32)  # CLS 池化
    norms = np.linalg.norm(vecs, axis=1, keepdims=True)
    norms[norms < 1e-9] = 1.0
    vecs = vecs / norms  # 归一化，余弦退化成点积
    return vecs.tolist()


class Handler(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    server_version = 'ElviEmbed/1.0'

    def handle_one_request(self):
        try:
            super().handle_one_request()
        except (ConnectionResetError, BrokenPipeError, ConnectionAbortedError, TimeoutError):
            # 客户端在读请求阶段超时或重置连接（如 WinError 10054）时安静关闭，避免刷屏 WRN
            self.close_connection = True

    def _json(self, code, payload):
        body = json.dumps(payload, ensure_ascii=False).encode('utf-8')
        try:
            self.send_response(code)
            self.send_header('Content-Type', 'application/json; charset=utf-8')
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        except (ConnectionResetError, BrokenPipeError, ConnectionAbortedError):
            # 客户端超时主动断开时安静忽略，避免 WinError 10054 刷屏
            pass

    def do_GET(self):
        if self.path.startswith('/health'):
            self._json(200, {
                'ok': _session is not None,
                'dim': _dim,
                'model': 'bge-m3-int8',
                'loadedSeconds': round(_ready_at, 2),
            })
        else:
            self._json(404, {'ok': False, 'error': 'unknown path'})

    def do_POST(self):
        if not self.path.startswith('/embed'):
            self._json(404, {'ok': False, 'error': 'unknown path'})
            return
        try:
            length = int(self.headers.get('Content-Length') or 0)
            raw = self.rfile.read(length) if length else b'{}'
            if _debug_log:
                with _debug_log_lock:
                    with open(_debug_log, 'a', encoding='utf-8') as fh:
                        fh.write('RAW len=%d %r' % (len(raw), raw[:150]) + chr(10))
            req = json.loads(raw.decode('utf-8') or '{}')
            if 'texts' in req:
                texts = [str(t) for t in (req.get('texts') or [])]
            else:
                texts = [str(req.get('text') or '')]
            if _debug_log:
                with _debug_log_lock:
                    with open(_debug_log, 'a', encoding='utf-8') as fh:
                        fh.write('batch=%d lens=%s head=%r' % (len(texts), [len(t) for t in texts[:4]], texts[0][:40] if texts else '') + chr(10))
            t0 = time.time()
            vectors = embed(texts)
            self._json(200, {
                'dim': _dim,
                'count': len(vectors),
                'millis': round((time.time() - t0) * 1000, 1),
                'vectors': vectors,
            })
        except Exception as ex:  # noqa: BLE001
            self._json(500, {'ok': False, 'error': '%s: %s' % (type(ex).__name__, ex)})

    def log_message(self, fmt, *args):
        pass


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--port', type=int, default=18778)
    ap.add_argument('--host', default='127.0.0.1')
    ap.add_argument('--model', default=DEFAULT_MODEL)
    ap.add_argument('--tokenizer', default=DEFAULT_TOKENIZER)
    ns = ap.parse_args()

    load(ns.model, ns.tokenizer)
    srv = ThreadingHTTPServer((ns.host, ns.port), Handler)
    print('embed-server ready on %s:%d dim=%d load=%.2fs'
          % (ns.host, ns.port, _dim, _ready_at), flush=True)
    srv.serve_forever()


if __name__ == '__main__':
    main()
