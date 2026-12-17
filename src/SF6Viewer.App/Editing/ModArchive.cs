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
