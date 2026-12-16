using System.Reflection;
using Silk.NET.Input;
using Silk.NET.OpenGL.Extensions.ImGui;

namespace SF6Viewer.App.Ui;

/// <summary>
/// Silk.NET's ImGui controller throws NotImplementedException for keys it has no ImGui key for (some keyboards' extra
/// keys, media keys, keys sent by input methods), and that closes the program. Its key handlers are swapped for copies
/// that skip such keys.
/// </summary>
public static class ImGuiKeyGuard
{
    /// <summary>True when the controller's handlers were found and replaced</summary>
    public static bool Install(ImGuiController controller, IInputContext input)
    {
        bool all = true;
        foreach (var kb in input.Keyboards)
        {
            all &= Swap(controller, "OnKeyDown", h => kb.KeyDown -= h, h => kb.KeyDown += h);
            all &= Swap(controller, "OnKeyUp", h => kb.KeyUp -= h, h => kb.KeyUp += h);
        }
        return all;
    }

    private static bool Swap(ImGuiController controller, string method, Action<Action<IKeyboard, Key, int>> remove, Action<Action<IKeyboard, Key, int>> add)
    {
        var m = typeof(ImGuiController).GetMethod(method, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
            [typeof(IKeyboard), typeof(Key), typeof(int)]);
        if (m is null) return false;
        Action<IKeyboard, Key, int> original;
        try
        {
            original = m.IsStatic
                ? m.CreateDelegate<Action<IKeyboard, Key, int>>()
                : m.CreateDelegate<Action<IKeyboard, Key, int>>(controller);
        }
        catch (ArgumentException) { return false; }
        remove(original);   // the same method on the same object: removes the controller's own subscription
        add((k, key, code) =>
        {
            if (key == Key.Unknown) return;
            try { original(k, key, code); }
            catch (NotImplementedException) { }   // a key ImGui has no name for: ignored
        });
        return true;
    }
}
