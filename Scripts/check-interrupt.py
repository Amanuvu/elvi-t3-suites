# -*- coding: utf-8 -*-
"""检查本会话是否有排队等待的新回合（协作式打断用）。

用法:
    python check-interrupt.py                    每个工具批次结束跑一次（默认单次检查）
    python check-interrupt.py --watch            前台持续轮询，发现排队就替他先回一句 QQ
    python check-interrupt.py --spawn-watch      后台静默起看门狗（长批次入口跑一次即可）

输出:
    NONE                      没有待处理的新消息
    INTERRUPT: ...             有排队回合，应立刻收手先回话
"""

import argparse
import json
import os
import subprocess
import sys
import time
import urllib.request

_ELVI_HOME = os.environ.get('ELVI_HOME', os.path.abspath(os.path.join(os.path.dirname(__file__), '..')))
CRED_PATH = os.environ.get('T3_MCP_CRED_PATH', os.path.join(_ELVI_HOME, 'Storage', 'Global', 't3-mcp-credentials.json'))
CRED_TTL_SECONDS = 12 * 3600


def refresh_credentials():
    """把自己这一回合的 T3 编排 MCP 凭据写进共享文件，供 Elvi.T3Bridge 调 t3_thread_interrupt。

    provider 进程换了凭据就轮换，所以每个批次跑一次。没有相关环境变量时静默跳过。
    """
    endpoint = os.environ.get('T3_ACP_MCP_ENDPOINT', '')
    authorization = os.environ.get('T3_ACP_MCP_AUTHORIZATION', '')
    thread_id = os.environ.get('T3CODE_THREAD_ID', '')
    if not (endpoint and authorization and thread_id):
        return 'CRED:SKIP'

    try:
        data = {}
        if os.path.exists(CRED_PATH):
            with open(CRED_PATH, encoding='utf-8-sig') as f:
                data = json.load(f) or {}
        threads = data.get('threads') or {}
        now = int(time.time())
        for key, value in list(threads.items()):
            if now - int(value.get('issuedAt') or 0) > CRED_TTL_SECONDS:
                threads.pop(key, None)
        threads[thread_id] = {
            'endpoint': endpoint,
            'authorization': authorization,
            'issuedAt': now,
        }
        data['threads'] = threads
        directory = os.path.dirname(CRED_PATH)
        if directory:
            os.makedirs(directory, exist_ok=True)
        with open(CRED_PATH, 'w', encoding='utf-8') as f:
            json.dump(data, f, ensure_ascii=False, indent=2)
        return 'CRED:OK'
    except Exception as e:
        return 'CRED:FAIL %s' % e

T3_HOME = os.environ.get('T3CODE_HOME', os.path.join(os.path.expanduser('~'), '.t3'))
T3_EXE = r'D:\T3 Code\T3 Code (Beta).exe'
T3_ENTRY = r'D:\T3 Code\resources\server.asar\apps\server\dist\bin.mjs'


def run_t3(args, timeout=25):
    env = dict(os.environ)
    env['ELECTRON_RUN_AS_NODE'] = '1'
    env['T3CODE_HOME'] = T3_HOME
    cp = subprocess.run(
        [T3_EXE, T3_ENTRY] + args,
        capture_output=True,
        env=env,
        timeout=timeout,
    )
    return cp.stdout.decode('utf-8', 'replace'), cp.stderr.decode('utf-8', 'replace'), cp.returncode


def resolve_thread(project, title):
    out, err, code = run_t3(['thread', 'list', '--base-dir', T3_HOME, '--project', project, '--json'])
    if code != 0:
        return ''
    try:
        threads = json.loads(out)
    except Exception:
        return ''
    best = None
    best_key = None
    for t in threads:
        if t.get('archived') or t.get('settled') or t.get('parentThreadId'):
            continue
        name = t.get('title') or ''
        score = 2 if name == title else (1 if title and title in name else 0)
        key = (score, t.get('updatedAt') or '')
        if best_key is None or key > best_key:
            best, best_key = t, key
    return (best or {}).get('threadId', '')


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--thread-id', default='')
    ap.add_argument('--project', default=os.environ.get('ELVI_PROJECT', ''))
    ap.add_argument('--title', default=os.environ.get('ELVI_TITLE', 'Assistant'))
    ap.add_argument('--watch', action='store_true', help='持续轮询，发现排队回合就立刻发送 QQ 提醒')
    ap.add_argument('--spawn-watch', action='store_true',
                    help='后台静默起一个看门狗（长批次开始时跑一次即可，不用手动管进程）')
    ap.add_argument('--interval', type=float, default=3.0)
    ap.add_argument('--max-seconds', type=float, default=1800.0)
    ap.add_argument('--qq-port', type=int, default=18769)
    ap.add_argument('--owner', type=int, default=int(os.environ.get('ELVI_OWNER_ID', '0')))
    ap.add_argument('--notify', default='我在忙长活，先应你一句，剩下的等我停手再说')
    ns = ap.parse_args()

    if ns.watch:
        return watch_loop(ns)

    if ns.spawn_watch:
        return spawn_watch(ns)

    result = check_once(ns)
    print(result)
    print(refresh_credentials())
    return 0


def spawn_watch(ns):
    """后台静默起看门狗，长批次入口调用一次就够，不用外部再管进程。"""
    if is_watch_running():
        print('WATCHER_ALREADY_RUNNING')
        return 0
    flags = 0
    if hasattr(subprocess, 'DETACHED_PROCESS'):
        flags = subprocess.DETACHED_PROCESS | subprocess.CREATE_NO_WINDOW
    args = [sys.executable, os.path.abspath(__file__), '--watch',
            '--interval', str(ns.interval), '--max-seconds', str(ns.max_seconds),
            '--qq-port', str(ns.qq_port), '--owner', str(ns.owner)]
    try:
        subprocess.Popen(args, creationflags=flags, stdin=subprocess.DEVNULL,
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, close_fds=True)
        print('WATCHER_STARTED')
    except Exception as e:
        print('WATCHER_FAILED %s' % e)
    return 0


def is_watch_running():
    try:
        cp = subprocess.run(
            ['powershell', '-NoProfile', '-Command',
             "(Get-CimInstance Win32_Process -Filter \"Name='python.exe'\" | "
             "Where-Object { $_.CommandLine -like '*check-interrupt.py*' -and $_.CommandLine -like '*--watch*' } | "
             "Measure-Object).Count"],
            capture_output=True, timeout=20)
        return int((cp.stdout or b'0').decode('utf-8', 'replace').strip() or 0) > 0
    except Exception:
        return False


def send_qq(port, owner, text):
    try:
        body = json.dumps({"Tool": "QChat", "Args": {"type": "private", "targetId": owner, "message": text}},
                          ensure_ascii=False).encode('utf-8')
        req = urllib.request.Request('http://127.0.0.1:%d/api/invoke' % port, data=body,
                                     headers={'Content-Type': 'application/json; charset=utf-8'})
        with urllib.request.urlopen(req, timeout=15) as resp:
            return resp.status == 200
    except Exception as e:
        print('SEND_FAIL %s' % e, flush=True)
        return False


def watch_loop(ns):
    """长任务期间的看门狗：一发现排队回合就替他先回一句 QQ，避免他干等。"""
    import time
    deadline = time.time() + ns.max_seconds
    notified = set()
    refresh_credentials()
    while time.time() < deadline:
        result = check_once(ns)
        if result.startswith('INTERRUPT'):
            key = result
            if key not in notified:
                notified.add(key)
                ok = send_qq(ns.qq_port, ns.owner, ns.notify)
                print('%s -> qq %s' % (result, 'sent' if ok else 'failed'), flush=True)
            else:
                print(result, flush=True)
        else:
            print(result, flush=True)
        time.sleep(max(1.0, ns.interval))
    return 0


def check_once(ns):
    thread_id = ns.thread_id or resolve_thread(ns.project, ns.title)
    if not thread_id:
        return 'NONE'

    out, err, code = run_t3(['thread', 'show', '--base-dir', T3_HOME, '--messages', '8', '--json', thread_id])
    try:
        data = json.loads(out)
    except Exception:
        return 'NONE'

    thread = data.get('thread') or {}
    active = thread.get('activeRunId') or ''
    latest = thread.get('latestRunId') or ''
    status = thread.get('status') or ''

    # 只有本会话正在跑（active 非空）时才可能存在排队回合；
    # 空闲时历史消息的 runId 天然都与 active 不同，不能当排队处理。
    if not active:
        return 'NONE'

    if latest and latest != active:
        return ('INTERRUPT: queued run waiting (active=%s latest=%s status=%s)'
                % (active.rsplit(':', 1)[-1], latest.rsplit(':', 1)[-1], status))

    return 'NONE'


if __name__ == '__main__':
    sys.exit(main())
