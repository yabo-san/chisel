using System.Collections.Generic;

namespace Engine.Input;

/// <summary>
/// Input for scripted test runs (<see cref="MainEngine.TestMode"/>): bindings read their state
/// from here, by binding id, instead of the keyboard, mouse or gamepad.
/// </summary>
public static class ScriptInput
{
    private static readonly HashSet<string> down = new();
    private static readonly HashSet<string> previous = new();

    public static void Set(string bindingId, bool isDown)
    {
        if (isDown) down.Add(bindingId); else down.Remove(bindingId);
    }

    public static void ReleaseAll() => down.Clear();

    public static bool IsDown(string bindingId) => down.Contains(bindingId);
    public static bool WasPressed(string bindingId) => down.Contains(bindingId) && !previous.Contains(bindingId);
    public static bool WasReleased(string bindingId) => !down.Contains(bindingId) && previous.Contains(bindingId);

    /// <summary>Call once per update, after the game has read its input.</summary>
    public static void EndFrame()
    {
        previous.Clear();
        previous.UnionWith(down);
    }
}
