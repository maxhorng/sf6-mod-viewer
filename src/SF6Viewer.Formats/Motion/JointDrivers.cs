using System.Text;
using System.Text.RegularExpressions;

namespace SF6Viewer.Formats.Motion;

/// <summary>What a joint driver changes on its bone</summary>
public enum DriverOutput { Translation = 0, Rotation = 1, Scale = 2 }

/// <summary>One input of a driver: a source bone's turn about one of its axes, mapped through three keys</summary>
/// <param name="Axis">0 = X, 1 = Y, 2 = Z of the source bone (its turn away from its bind pose)</param>
/// <param name="In">Source angles in degrees</param>
/// <param name="Out">Values at those angles (degrees, centimeters or scale)</param>
public sealed record DriverInput(string Source, int Mode, int Axis, float[] In, float[] Out)
{
    /// <summary>The value at a source angle: straight lines between the keys, held past the ends. In modes 0 and 1 the
    /// middle key is usually left empty (0, 0: Ryu's scale keys 45 → 1, 90 → 1.5), and is then not a key.</summary>
    public float Evaluate(float angle)
    {
        bool emptyMiddle = Mode is 0 or 1 && In[1] == 0 && Out[1] == 0;
        var pairs = emptyMiddle ? [(In[0], Out[0]), (In[2], Out[2])] : In.Zip(Out).ToArray();
        var keys = pairs.OrderBy(k => k.Item1).Select(k => (First: k.Item1, Second: k.Item2)).ToArray();
        if (angle <= keys[0].First) return keys[0].Second;
        for (int i = 1; i < keys.Length; i++)
        {
            var (a, va) = keys[i - 1];
            var (b, vb) = keys[i];
            if (angle <= b) return b - a < 1e-6f ? vb : va + (vb - va) * (angle - a) / (b - a);
        }
        return keys[^1].Second;
    }
}

/// <summary>A helper joint (..._HJ) moved by other bones' turns: one axis of its rotation, position or scale</summary>
public sealed record JointDriver(string Target, DriverOutput Output, int Axis, List<DriverInput> Inputs);

/// <summary>
/// The game's joint driver files (.jcns.22, listed in a part's _jcs.user.2). The game turns, moves and scales the helper
/// joints (knee caps, elbows, wrists, shoulder muscles) from the animated bones with them, so the skin keeps its shape when
/// a joint bends. Layout found by inspection:
/// header u16 driver count at 0xA2; drivers of 80 bytes from 0xC0: u64 0, u64 inputs offset, u64 target name offset
/// (UTF-16), u64 0, u32 target hash, u32, then u8 0, u8 input count, u8, u8 output (0 move, 1 turn, 2 scale), u8, u8 axis.
/// Inputs of 72 bytes each: u64 0, u64 source name offset, u32 source hash, u32, u8 mode, u8 3, u8 source axis, 5 pad,
/// 3 key angles, 3 values, 4 floats.
/// </summary>
public static class JointDriverFile
{
    public static List<JointDriver> Read(byte[] d)
    {
        var list = new List<JointDriver>();
        if (d.Length < 0xC0 || Encoding.ASCII.GetString(d, 4, 4) != "jcns") return list;
        int count = BitConverter.ToUInt16(d, 0xA2);
        for (int i = 0; i < count; i++)
        {
            int o = 0xC0 + i * 80;
            if (o + 80 > d.Length) break;
            long inputs = BitConverter.ToInt64(d, o + 8), nameOff = BitConverter.ToInt64(d, o + 16);
            int nIn = d[o + 41], output = d[o + 43], axis = d[o + 45];
            if (output > 2 || axis > 2 || nIn == 0 || nIn > 16) continue;
            string target = Utf16(d, nameOff);
            if (target.Length == 0) continue;
            var ins = new List<DriverInput>();
            for (int k = 0; k < nIn; k++)
            {
                long r = inputs + k * 72L;
                if (r < 0 || r + 72 > d.Length) break;
                string src = Utf16(d, BitConverter.ToInt64(d, (int)r + 8));
                int mode = d[r + 24], srcAxis = d[r + 26];
                if (src.Length == 0 || srcAxis > 2) continue;
                var f = new float[6];
                for (int j = 0; j < 6; j++) f[j] = BitConverter.ToSingle(d, (int)r + 32 + j * 4);
                if (f.Any(x => !float.IsFinite(x))) continue;
                ins.Add(new DriverInput(src, mode, srcAxis, f[..3], f[3..]));
            }
            if (ins.Count > 0) list.Add(new JointDriver(target, (DriverOutput)output, axis, ins));
        }
        return list;
    }

    /// <summary>The .jcns files a _jcs.user.2 names (as written there: "Product/Model/.../x.jcns")</summary>
    public static List<string> ListedFiles(byte[] user) =>
        Regex.Matches(Encoding.Unicode.GetString(user), @"[ -~]+?\.jcns", RegexOptions.IgnoreCase)
            .Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string Utf16(byte[] d, long off)
    {
        if (off <= 0 || off >= d.Length) return "";
        int e = (int)off;
        while (e + 1 < d.Length && (d[e] != 0 || d[e + 1] != 0)) e += 2;
        return Encoding.Unicode.GetString(d, (int)off, e - (int)off);
    }
}
