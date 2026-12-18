using SharpCompress.Archives;

namespace SF6Viewer.App.Editing;

/// <summary>
/// Mod archives as they come from Nexus: .zip, .rar and .7z (made with WinRAR, WinZip, 7-Zip...). Each file is unpacked
/// under the given folder only; an entry whose path leads outside it is skipped.
/// </summary>
public static class ModArchive
{
    public static readonly string[] Extensions = [".zip", ".rar", ".7z"];

    /// <summary>The file dialog filter for mod archives</summary>
    public const string Filter = "Mod (*.zip;*.rar;*.7z)|*.zip;*.rar;*.7z";

    public static bool IsArchive(string path) => Extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>The file paths in an archive, without unpacking it</summary>
    public static List<string> List(string archive)
    {
        using var a = ArchiveFactory.OpenArchive(archive);
        return a.Entries.Where(e => !e.IsDirectory && !string.IsNullOrEmpty(e.Key)).Select(e => e.Key!.Replace("\\", "/")).ToList();
    }

    /// <summary>The paths and bytes of the archive's files whose path matches, without unpacking the rest</summary>
    public static List<(string Path, byte[] Data)> Read(string archive, Func<string, bool> match)
    {
        var list = new List<(string, byte[])>();
        using var a = ArchiveFactory.OpenArchive(archive);
        foreach (var e in a.Entries)
        {
            if (e.IsDirectory || string.IsNullOrEmpty(e.Key)) continue;
            string p = e.Key.Replace("\\", "/");
            if (!match(p)) continue;
            using var ms = new MemoryStream();
            using (var s = e.OpenEntryStream()) s.CopyTo(ms);
            list.Add((p, ms.ToArray()));
        }
        return list;
    }

    public static void Extract(string archive, string folder)
    {
        var root = Path.GetFullPath(folder);
        Directory.CreateDirectory(root);
        string rootSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        using var a = ArchiveFactory.OpenArchive(archive);
        foreach (var entry in a.Entries)
        {
            if (entry.IsDirectory || string.IsNullOrEmpty(entry.Key)) continue;
            var dst = Path.GetFullPath(Path.Combine(root, entry.Key.Replace("\\", "/").TrimStart('/')));
            if (!dst.StartsWith(rootSep, StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            using var input = entry.OpenEntryStream();
            using var output = File.Create(dst);
            input.CopyTo(output);
        }
    }
}
