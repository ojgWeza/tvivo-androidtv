namespace Tvivo.Core;

/// <summary>Decides when cinema playback chrome can be hidden after pointer inactivity.</summary>
public static class CinemaIdlePolicy
{
    public static readonly TimeSpan HideDelay = TimeSpan.FromSeconds(3);

    public static bool ShouldHideControls(
        TimeSpan idleFor,
        bool isPlaying,
        bool flyoutOpen,
        bool dragging,
        bool keyboardInteractionActive,
        bool pointerOverChrome = false,
        bool isUserPaused = false) =>
        (isPlaying || isUserPaused) && idleFor >= HideDelay && !flyoutOpen && !dragging && !keyboardInteractionActive && !pointerOverChrome;

    /// <summary>
    /// Screenshot keys and bare modifiers must not bring the chrome back, or Win+Shift+S and
    /// PrintScreen would capture the controls.
    /// </summary>
    public static bool KeyRevealsControls(int virtualKey) => virtualKey is not (
        0x2C or // PrintScreen
        0x5B or 0x5C or // Windows keys
        0x10 or 0xA0 or 0xA1 or // Shift
        0x11 or 0xA2 or 0xA3 or // Control
        0x12 or 0xA4 or 0xA5); // Alt
}
