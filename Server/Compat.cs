using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace CsIscsi;

/// <summary>Replacements for APIs that do not exist in .NET Framework 4.7.2.</summary>
static class Compat
{
    const string HexDigits = "0123456789ABCDEF";

    public static string Hex(byte[] b) => Hex(b, 0, b.Length);

    public static string Hex(byte[] b, int off, int n)
    {
        var c = new char[n * 2];
        for (int i = 0; i < n; i++)
        {
            c[i * 2] = HexDigits[b[off + i] >> 4];
            c[i * 2 + 1] = HexDigits[b[off + i] & 15];
        }
        return new string(c);
    }

    static int Nib(char c)
    {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        throw new FormatException("bad hex digit");
    }

    public static byte[] FromHex(string s)
    {
        if (s.Length % 2 != 0) throw new FormatException("odd hex length");
        var r = new byte[s.Length / 2];
        for (int i = 0; i < r.Length; i++) r[i] = (byte)((Nib(s[i * 2]) << 4) | Nib(s[i * 2 + 1]));
        return r;
    }

    public static byte[] Random(int n)
    {
        using (var g = RandomNumberGenerator.Create())
        {
            var b = new byte[n];
            g.GetBytes(b);
            return b;
        }
    }

    public static byte[] Md5(byte[] d)
    {
        using (var m = MD5.Create()) return m.ComputeHash(d);
    }

    public static byte[] Sha1(byte[] d)
    {
        using (var m = SHA1.Create()) return m.ComputeHash(d);
    }

    public static bool FixedEq(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        int x = 0;
        for (int i = 0; i < a.Length; i++) x |= a[i] ^ b[i];
        return x == 0;
    }

    public static byte[] Slice(byte[] b, int off, int n)
    {
        var r = new byte[n];
        Buffer.BlockCopy(b, off, r, 0, n);
        return r;
    }

    public static bool AllZero(byte[] b, int n)
    {
        for (int i = 0; i < n; i++) if (b[i] != 0) return false;
        return true;
    }

    public static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;

    /// <summary>Converts an IPv4-mapped IPv6 address (::ffff:a.b.c.d) to plain IPv4.</summary>
    public static IPAddress Unmap(IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetworkV6) return a;
        var b = a.GetAddressBytes();
        for (int i = 0; i < 10; i++) if (b[i] != 0) return a;
        if (b[10] != 0xFF || b[11] != 0xFF) return a;
        return new IPAddress(new[] { b[12], b[13], b[14], b[15] });
    }
}

/// <summary>JSON via JavaScriptSerializer (built into .NET Framework, no NuGet packages needed).</summary>
static class Json
{
    static JavaScriptSerializer S() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

    public static string Serialize(object o, bool indent = true)
    {
        string s = S().Serialize(o);
        return indent ? Pretty(s) : s;
    }

    public static T Deserialize<T>(string s) => S().Deserialize<T>(s);

    static string Pretty(string j)
    {
        var sb = new StringBuilder();
        int ind = 0;
        bool str = false;
        for (int i = 0; i < j.Length; i++)
        {
            char c = j[i];
            if (str)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < j.Length) sb.Append(j[++i]);
                else if (c == '"') str = false;
                continue;
            }
            switch (c)
            {
                case '"': str = true; sb.Append(c); break;
                case '{':
                case '[':
                    sb.Append(c);
                    if (i + 1 < j.Length && (j[i + 1] == '}' || j[i + 1] == ']')) { sb.Append(j[++i]); break; }
                    ind++;
                    sb.Append('\n').Append(' ', ind * 2);
                    break;
                case '}':
                case ']':
                    ind--;
                    sb.Append('\n').Append(' ', ind * 2).Append(c);
                    break;
                case ',':
                    sb.Append(c).Append('\n').Append(' ', ind * 2);
                    break;
                case ':': sb.Append(": "); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
