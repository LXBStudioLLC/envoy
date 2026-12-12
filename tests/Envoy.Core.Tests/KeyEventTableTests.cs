using Envoy.Core.Services;
using Xunit;

namespace Envoy.Core.Tests;

/// <summary>
/// Wave-8 pins: the keystroke table produces browser-plausible key events —
/// uppercase and shifted symbols carry the Shift modifier with the shifted
/// char as text, digits map to their DigitN codes, newlines/tabs are never
/// key events during a fill, and non-ASCII falls back to text insertion.
/// </summary>
public sealed class KeyEventTableTests
{
    [Fact]
    public void UppercaseLetter_CarriesShiftAndUpperKey()
    {
        var ok = CdpBrowserService.TryBuildKeyEvent('A', out var keyDown, out var meta);

        Assert.True(ok);
        Assert.Equal("KeyA", meta.Code);
        Assert.Equal("A", meta.Key);
        Assert.Equal(65, meta.Vk);
        Assert.True(meta.NeedsShift);
        Assert.True(((int)keyDown.GetType().GetProperty("modifiers")!.GetValue(keyDown)! & 8) != 0);
    }

    [Fact]
    public void LowercaseLetter_NoShift()
    {
        var ok = CdpBrowserService.TryBuildKeyEvent('z', out _, out var meta);

        Assert.True(ok);
        Assert.Equal("KeyZ", meta.Code);
        Assert.Equal("z", meta.Key);
        Assert.False(meta.NeedsShift);
    }

    [Fact]
    public void AtSign_MapsToDigit2WithShift()
    {
        var ok = CdpBrowserService.TryBuildKeyEvent('@', out var keyDown, out var meta);

        Assert.True(ok);
        Assert.Equal("Digit2", meta.Code);
        Assert.Equal("@", meta.Key);
        Assert.Equal(50, meta.Vk);
        Assert.True((int)keyDown.GetType().GetProperty("modifiers")!.GetValue(keyDown)! == 8);
    }

    [Fact]
    public void Digits_Six_Four_Unshifted()
    {
        Assert.True(CdpBrowserService.TryBuildKeyEvent('6', out _, out var six));
        Assert.Equal("Digit6", six.Code);
        Assert.Equal(54, six.Vk);
        Assert.False(six.NeedsShift);

        Assert.True(CdpBrowserService.TryBuildKeyEvent('4', out _, out var four));
        Assert.Equal("Digit4", four.Code);
        Assert.Equal(52, four.Vk);
    }

    [Theory]
    [InlineData('\n')]
    [InlineData('\r')]
    [InlineData('\t')]
    public void NewlineAndTab_AreNeverKeyEvents(char ch)
    {
        // Enter/Tab during a fill could submit the form or blur into the next
        // field — the caller inserts them as text (or drops them) instead.
        Assert.False(CdpBrowserService.TryBuildKeyEvent(ch, out _, out _));
    }

    [Fact]
    public void NonAscii_FallsBackToInsertText()
    {
        Assert.False(CdpBrowserService.TryBuildKeyEvent('é', out _, out _));
        Assert.False(CdpBrowserService.TryBuildKeyEvent('中', out _, out _));
    }

    [Fact]
    public void SemicolonAndQuote_MapToTheirKeys()
    {
        Assert.True(CdpBrowserService.TryBuildKeyEvent(';', out _, out var semi));
        Assert.Equal(("Semicolon", ";", 186), (semi.Code, semi.Key, semi.Vk));

        Assert.True(CdpBrowserService.TryBuildKeyEvent('"', out _, out var quote));
        Assert.Equal(("Quote", "\"", 222), (quote.Code, quote.Key, quote.Vk));
        Assert.True(quote.NeedsShift);
    }
}
