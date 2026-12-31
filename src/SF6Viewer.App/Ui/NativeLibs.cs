using System.Reflection;
using System.Runtime.InteropServices;

namespace SF6Viewer.App.Ui;

/// <summary>
/// The program's three native libraries (window, interface, and the Visual C++ runtime the window library needs, which
/// some PCs don't have). They are inside the program and written out here, not by .NET's single-file unpacking: when
/// that can't write to the temp folder, or an antivirus takes a file away, the program ends without a word.
/// </summary>
public static class NativeLibs
{
    private const string Runtime = "vcruntime140.dll", Window = "glfw3.dll", Interface = "cimgui.dll";

    public sealed class BlockedException(string details) : Exception(details);

    /// <summary>Call before anything uses a window. Throws <see cref="BlockedException"/> when no folder works.</summary>
    public static void Load()
    {
        var errors = new List<string>();
        var loaded = new Dictionary<string, (nint handle, string path)>();
        // The one in Windows when there is one; a copy of ours otherwise. SF6_RUNTIME_TEST: another file in its place (tests)
        bool haveRuntime = NativeLibrary.TryLoad(Environment.GetEnvironmentVariable("SF6_RUNTIME_TEST") ?? Path.Combine(Environment.SystemDirectory, Runtime), out var runtime);
        LoadAll();
        if (haveRuntime && !loaded.ContainsKey(Window))
        {
            // The one in Windows is too old or damaged for the window library: ours instead
            NativeLibrary.Free(runtime);
            haveRuntime = false;
            LoadAll();
        }
        if (!loaded.TryGetValue(Window, out var glfw) || !loaded.TryGetValue(Interface, out var imgui))
            throw new BlockedException(string.Join("\n", errors));

        void LoadAll()
        {
            foreach (var folder in Folders())
                foreach (var name in haveRuntime ? new[] { Window, Interface } : [Runtime, Window, Interface])
                {
                    if (loaded.ContainsKey(name)) continue;
                    try
                    {
                        var file = Write(folder, name);
                        loaded[name] = (NativeLibrary.Load(file), file);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or TypeLoadException or BadImageFormatException or ArgumentException or NotSupportedException or System.Security.SecurityException)
                    { errors.Add($"{Path.Combine(folder, name)}: {e.Message}"); }
                }
        }

        if (Silk.NET.Core.Loader.PathResolver.Default is Silk.NET.Core.Loader.DefaultPathResolver resolver)
            resolver.Resolvers.Insert(0, name => Path.GetFileNameWithoutExtension(name).Equals("glfw3", StringComparison.OrdinalIgnoreCase) ? [glfw.path] : []);
        NativeLibrary.SetDllImportResolver(typeof(ImGuiNET.ImGui).Assembly, (name, _, _) =>
            Path.GetFileNameWithoutExtension(name).Equals("cimgui", StringComparison.OrdinalIgnoreCase) ? imgui.handle : 0);
    }

    private static IEnumerable<string> Folders()
    {
        if (Environment.GetEnvironmentVariable("SF6_NATIVE_TEST") is { } test) return test.Split('|');   // tests: folders that don't work
        var list = new List<string>();
        void Add(Func<string> root, string sub)
        {
            try { if (root() is { Length: > 0 } r) list.Add(Path.Combine(r, sub)); } catch (Exception) { }
        }
        Add(() => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Path.Combine("SF6ModViewer", "native"));
        Add(Path.GetTempPath, Path.Combine("SF6ModViewer", "native"));
        Add(() => AppContext.BaseDirectory, "native");
        return list;
    }

    /// <summary>The library in a folder named after its content, so versions never overwrite each other; written again when it differs</summary>
    private static string Write(string folder, string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("native/" + name) ?? throw new FileNotFoundException(name);
        var data = new byte[s.Length];
        s.ReadExactly(data);
        var dir = Path.Combine(folder, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data))[..12].ToLowerInvariant());
        var file = Path.Combine(dir, name);
        if (File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(data)) return file;
        Directory.CreateDirectory(dir);
        var tmp = file + "." + Environment.ProcessId + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, file, true);
        return file;
    }
}
