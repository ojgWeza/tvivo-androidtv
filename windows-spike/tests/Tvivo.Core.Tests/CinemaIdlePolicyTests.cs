using Tvivo.Core;
using Xunit;

namespace Tvivo.Core.Tests;

public sealed class CinemaIdlePolicyTests
{
    [Theory]
    [InlineData(2999, false)]
    [InlineData(3000, true)]
    [InlineData(5000, true)]
    public void Hides_at_the_shared_three_second_deadline(int idleMilliseconds, bool expected) =>
        Assert.Equal(expected, CinemaIdlePolicy.ShouldHideControls(
            TimeSpan.FromMilliseconds(idleMilliseconds), isPlaying: true,
            flyoutOpen: false, dragging: false, keyboardInteractionActive: false));

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void Keeps_controls_visible_when_playback_or_an_interaction_requires_them(
        bool isPlaying, bool flyoutOpen, bool dragging) =>
        Assert.False(CinemaIdlePolicy.ShouldHideControls(
            TimeSpan.FromSeconds(10), isPlaying, flyoutOpen, dragging, keyboardInteractionActive: false));

    [Theory]
    [InlineData(2999, false, false)]
    [InlineData(3000, false, true)]
    [InlineData(3000, true, false)]
    public void Hides_while_user_paused_unless_pointer_is_on_the_controls(
        int idleMilliseconds, bool pointerOverChrome, bool expected) =>
        Assert.Equal(expected, CinemaIdlePolicy.ShouldHideControls(
            TimeSpan.FromMilliseconds(idleMilliseconds), isPlaying: false,
            flyoutOpen: false, dragging: false, keyboardInteractionActive: false,
            pointerOverChrome: pointerOverChrome, isUserPaused: true));

    [Theory]
    [InlineData(0x2C, false)] // PrintScreen
    [InlineData(0x5B, false)] // Windows
    [InlineData(0xA0, false)] // Left Shift
    [InlineData(0x20, true)] // Space
    [InlineData(0x25, true)] // Left arrow
    [InlineData(0x53, true)] // S
    public void Screenshot_and_modifier_keys_do_not_reveal_controls(int virtualKey, bool expected) =>
        Assert.Equal(expected, CinemaIdlePolicy.KeyRevealsControls(virtualKey));

    [Fact]
    public void Keeps_controls_visible_during_keyboard_interaction() =>
        Assert.False(CinemaIdlePolicy.ShouldHideControls(
            TimeSpan.FromSeconds(10), isPlaying: true, flyoutOpen: false,
            dragging: false, keyboardInteractionActive: true));

    [Fact]
    public void Keeps_controls_visible_while_pointer_is_over_player_chrome() =>
        Assert.False(CinemaIdlePolicy.ShouldHideControls(
            TimeSpan.FromSeconds(10), isPlaying: true, flyoutOpen: false,
            dragging: false, keyboardInteractionActive: false, pointerOverChrome: true));
}
