using System.Text;

namespace Elvi.QQSuite.Core;

/// <summary>
/// 轻量文本向量化：中文按字与二元组、英文按词做特征哈希，落成固定维度并 L2 归一化。
/// 目的是在没有嵌入模型时也能给记忆库提供可用的向量召回，维度与 Alife 的 memory_index.duckdb 对齐（512）。
/// 若之后配置了真正的嵌入模型，只需替换 Embed 的实现，索引结构与检索逻辑不变。
/// </summary>
public static class MemoryVectors
{
    public const int DefaultDim = 512;

    public static float[] Embed(string? text, int dim = DefaultDim)
    {
        if (dim <= 0) dim = DefaultDim;
        float[] vec = new float[dim];
        if (string.IsNullOrWhiteSpace(text))
            return vec;

        string s = Normalize(text);
        Dictionary<int, float> tf = new();

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) continue;
            Bump(tf, HashOf(c.ToString()), 1f);
            if (i + 1 < s.Length)
            {
                char n = s[i + 1];
                if (!char.IsWhiteSpace(n))
                    Bump(tf, HashOf(new string([c, n])), 1.2f);
            }
            if (i + 2 < s.Length)
            {
                char n2 = s[i + 2];
                if (!char.IsWhiteSpace(n2))
                    Bump(tf, HashOf(new string([c, s[i + 1], n2])), 0.8f);
            }
        }

        foreach ((int h, float w) in tf)
        {
            int idx = (int)((uint)h % (uint)dim);
            float sign = ((h >> 16) & 1) == 0 ? 1f : -1f;
            vec[idx] += sign * (float)Math.Log(1.0 + w);
        }

        double norm = 0;
        foreach (float v in vec) norm += v * v;
        norm = Math.Sqrt(norm);
        if (norm > 1e-9)
        {
            float inv = (float)(1.0 / norm);
            for (int i = 0; i < vec.Length; i++) vec[i] *= inv;
        }
        return vec;
    }

    public static double Cosine(float[]? a, float[]? b)
    {
        if (a == null || b == null || a.Length == 0 || a.Length != b.Length) return 0;
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        if (na <= 1e-12 || nb <= 1e-12) return 0;
        return dot / Math.Sqrt(na * nb);
    }

    private static void Bump(Dictionary<int, float> tf, int key, float w)
        => tf[key] = tf.TryGetValue(key, out float cur) ? cur + w : w;

    private static int HashOf(string token)
    {
        // FNV-1a，稳定跨进程（不能用 string.GetHashCode，它有随机化）
        const int offset = unchecked((int)2166136261);
        const int prime = 16777619;
        int hash = offset;
        foreach (byte b in Encoding.UTF8.GetBytes(token))
        {
            hash ^= b;
            hash *= prime;
        }
        return hash;
    }

    private static string Normalize(string text)
    {
        StringBuilder sb = new(text.Length);
        foreach (char c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c > 0x2E80) sb.Append(c);
            else sb.Append(' ');
        }
        return sb.ToString();
    }
}
