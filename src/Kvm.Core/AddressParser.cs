using System.Net;
using System.Text;

namespace Kvm.Core;

/// <summary>
/// 解析「IP 或 IP:端口」。容忍中文输入法带进来的全角字符、全角冒号、中文句号、前后空格和 http:// 前缀，
/// 避免把带脏字符的地址当成主机名去做 DNS 解析（表现为「不知道这样的主机」）。
/// </summary>
public static class AddressParser
{
    public static bool TryParse(string? text, int defaultPort, out string host, out int port)
    {
        host = "";
        port = defaultPort;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var normalized = Normalize(text);
        if (normalized.Length == 0) return false;

        string hostPart;
        string? portPart;

        int colon = normalized.LastIndexOf(':');
        if (colon > 0 && normalized.IndexOf(':') == colon)
        {
            hostPart = normalized[..colon];
            portPart = normalized[(colon + 1)..];
        }
        else if (colon < 0)
        {
            int space = normalized.IndexOf(' ');
            if (space > 0 && normalized.IndexOf(' ', space + 1) < 0)
            {
                hostPart = normalized[..space];
                portPart = normalized[(space + 1)..];
            }
            else
            {
                hostPart = normalized;
                portPart = null;
            }
        }
        else
        {
            return false; // 多个冒号，既不是 IPv4 也不是 IPv4:端口
        }

        if (portPart != null)
        {
            if (!int.TryParse(portPart, out port) || port < 1 || port > 65535) return false;
        }

        hostPart = hostPart.Trim();
        if (hostPart.Length == 0 || hostPart.Contains(' ')) return false;

        // 只由数字和点组成：必须是完整的 4 段 IPv4，否则就是残缺 IP 或把别的数字填进了地址栏
        if (hostPart.All(c => char.IsDigit(c) || c == '.'))
        {
            if (!TryParseIPv4(hostPart, out var canonical)) return false;
            host = canonical;
            return true;
        }

        // 其余按主机名处理：只允许 ASCII 字母数字、连字符和点（避免把带中文的句子当主机名去解析）
        foreach (var c in hostPart)
        {
            bool ok = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '.';
            if (!ok) return false;
        }
        host = hostPart;
        return true;
    }

    /// <summary>严格的点分十进制 IPv4：必须 4 段、每段 0~255、不允许前导零。
    /// 不用 IPAddress.TryParse 是因为它会接受 "192.168.1"（当成 192.168.0.1）和 "729058" 这类简写。</summary>
    private static bool TryParseIPv4(string s, out string canonical)
    {
        canonical = "";
        var parts = s.Split('.');
        if (parts.Length != 4) return false;

        var bytes = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            var p = parts[i];
            if (p.Length == 0 || p.Length > 3) return false;
            if (p.Length > 1 && p[0] == '0') return false;
            if (!int.TryParse(p, out int v) || v < 0 || v > 255) return false;
            bytes[i] = (byte)v;
        }
        canonical = $"{bytes[0]}.{bytes[1]}.{bytes[2]}.{bytes[3]}";
        return true;
    }

    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var raw in text)
        {
            char c = raw;
            if (c >= '\uFF01' && c <= '\uFF5E') c = (char)(c - 0xFEE0); // 全角 ASCII → 半角
            switch (c)
            {
                case '。':
                case '、':
                case '，':
                case ',':
                    c = '.';
                    break;
                case '\u3000':
                case '\u00A0':
                    c = ' ';
                    break;
                case '\u200B':
                case '\u200C':
                case '\u200D':
                case '\uFEFF':
                    continue; // 零宽字符直接丢掉
            }
            sb.Append(c);
        }

        var s = sb.ToString().Trim().Trim('"', '\'', '“', '”');
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        else if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s = s[8..];
        int slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        return s.Trim();
    }
}
