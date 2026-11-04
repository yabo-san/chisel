using System;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;

namespace Engine.Rendering;

/// <summary>
/// -display &lt;n|WxH|crt|name&gt; puts the game on one monitor, borderless at that monitor's desktop size
/// ("crt" = the first 1024x768 display).
/// Hooks: MainEngine.Initialize calls ReadArgs; RenderEngine.RebuildDisplay calls AfterRebuild.
/// </summary>
public static class DisplaySelect
{
    [StructLayout(LayoutKind.Sequential)]
    public struct SDL_Rect { public int x, y, w, h; }

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] static extern int SDL_GetNumVideoDisplays();
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] static extern int SDL_GetDisplayBounds(int displayIndex, out SDL_Rect rect);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr SDL_GetDisplayName(int displayIndex);

    /// <summary>The display the game was asked to open on, or -1 (the engine's own behaviour).</summary>
    public static int Target { get; private set; } = -1;

    public static SDL_Rect GetBounds(int i) { SDL_GetDisplayBounds(i, out var r); return r; }
    public static string GetName(int i) => Marshal.PtrToStringUTF8(SDL_GetDisplayName(i)) ?? "";

    /// <summary>Reads -display. False (after printing the connected displays) when it names one that isn't there.</summary>
    public static bool ReadArgs()
    {
        var args = Environment.GetCommandLineArgs();
        string spec = null;
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "-display") spec = args[i + 1];
        if (spec == null) return true;

        Target = Find(spec);
        // RebuildDisplay places the window on RenderEngine.TargetDisplay after
        // AfterRebuild runs; unset, that's display 0 (the ultrawide). Both have to name the same display.
        if (Target >= 0) { RenderEngine.TargetDisplay = Target; return true; }
        System.Console.Error.WriteLine($"Display '{spec}' not found. Connected displays:\n{Describe()}");
        return false;
    }

    /// <summary>A 1-based index ("3"), a desktop size ("1024x768"), "crt", or part of the display's name; -1 if none.</summary>
    public static int Find(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return -1;
        int count = SDL_GetNumVideoDisplays();
        if (spec.Equals("crt", StringComparison.OrdinalIgnoreCase)) spec = "1024x768";
        if (int.TryParse(spec, out int n)) return n >= 1 && n <= count ? n - 1 : -1;
        var parts = spec.ToLowerInvariant().Split('x');
        if (parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h))
        {
            for (int i = 0; i < count; i++) { var b = GetBounds(i); if (b.w == w && b.h == h) return i; }
            return -1;
        }
        for (int i = 0; i < count; i++)
            if (GetName(i).Contains(spec, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    public static string Describe()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < SDL_GetNumVideoDisplays(); i++)
        {
            var b = GetBounds(i);
            sb.Append($"  {i + 1}: {GetName(i)} {b.w}x{b.h} at ({b.x},{b.y})\n");
        }
        return sb.ToString();
    }

    /// <summary>After the engine sets up its window: move it onto the target display, borderless, at its size.</summary>
    public static void AfterRebuild()
    {
        if (Target < 0) return;
        var b = GetBounds(Target);
        var gdm = RenderEngine.GraphicsDeviceManager;
        var window = MainEngine.Instance.Window;

        MainEngine.Width = b.w;
        MainEngine.Height = b.h;
        gdm.IsFullScreen = false;
        gdm.HardwareModeSwitch = false;
        gdm.PreferredBackBufferWidth = b.w;
        gdm.PreferredBackBufferHeight = b.h;
        window.IsBorderless = true;
        gdm.ApplyChanges();
        window.Position = new Point(b.x, b.y);
        RenderEngine.RecalculateRenderTargets();
    }
}
