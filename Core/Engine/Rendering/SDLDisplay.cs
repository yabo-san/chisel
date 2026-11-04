using System;
using System.Runtime.InteropServices;

public static class SDLDisplay
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SDL_DisplayMode
    {
        public uint format;
        public int w;
        public int h;
        public int refresh_rate;
        public IntPtr driverdata;
    }

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SDL_GetNumVideoDisplays();

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SDL_GetNumDisplayModes(int displayIndex);

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SDL_GetDisplayMode(int displayIndex, int modeIndex, out SDL_DisplayMode mode);

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SDL_GetCurrentDisplayMode(int displayIndex, out SDL_DisplayMode mode);

    [StructLayout(LayoutKind.Sequential)]
    public struct SDL_Rect { public int x, y, w, h; }

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SDL_GetDisplayBounds(int displayIndex, out SDL_Rect rect);

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SDL_GetDisplayName(int displayIndex);

    public static int DisplayCount => SDL_GetNumVideoDisplays();

    /// <summary>Desktop bounds of a display, in virtual-screen coordinates.</summary>
    public static SDL_Rect GetBounds(int displayIndex)
    {
        SDL_GetDisplayBounds(displayIndex, out var r);
        return r;
    }

    public static string GetName(int displayIndex) => Marshal.PtrToStringUTF8(SDL_GetDisplayName(displayIndex)) ?? "";

    /// <summary>
    /// Finds a display by a launch spec: a 1-based index ("3"), a size ("1024x768"), "crt" (the
    /// first display whose desktop is 1024x768, a CRT), or part of its name.
    /// Returns -1 if nothing matches.
    /// </summary>
    public static int Find(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return -1;
        int count = DisplayCount;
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
        for (int i = 0; i < DisplayCount; i++)
        {
            var b = GetBounds(i);
            sb.Append($"  {i + 1}: {GetName(i)} {b.w}x{b.h} at ({b.x},{b.y})\n");
        }
        return sb.ToString();
    }

    public static int GetMaxRefreshRateForCurrentResolution(int displayIndex = 0)
    {
        SDL_GetCurrentDisplayMode(displayIndex, out var current);
        int max = current.refresh_rate;

        int count = SDL_GetNumDisplayModes(displayIndex);
        for (int i = 0; i < count; i++)
        {
            SDL_GetDisplayMode(displayIndex, i, out var mode);
            if (mode.w == current.w && mode.h == current.h && mode.refresh_rate > max)
                max = mode.refresh_rate;
        }
        return max;
    }
}