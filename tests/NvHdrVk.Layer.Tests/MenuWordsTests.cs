using System.Text;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Overlay;
using NvVkCommon.Overlay;

namespace NvHdrVk.Layer.Tests;

/// <summary>What the layer words for the menu fits the menu's lines, which hold 255 bytes and cut what is longer.</summary>
public class MenuWordsTests
{
    [Fact]
    public void Why_a_game_is_not_converted_and_what_to_do_about_it_are_each_a_line_that_holds_them_whole()
    {
        var line = new MenuLine();
        foreach (var refusal in Enum.GetValues<ConversionRefusal>())
        {
            // As LayerMenu says them.
            var reason = $"This game is not converted. {refusal.Why()}";
            line.Set(reason);
            Assert.Equal(reason, Encoding.UTF8.GetString(line.Text));
            line.Set(refusal.Advice());
            Assert.Equal(refusal.Advice(), Encoding.UTF8.GetString(line.Text));
        }

        // The one a Proton game on XWayland gets, which is the one with the most to say.
        line.Set(ConversionRefusal.NoHdrFormat.Advice());
        Assert.Contains("PROTON_ENABLE_WAYLAND=1", Encoding.UTF8.GetString(line.Text), StringComparison.Ordinal);
        Assert.EndsWith("gamescope --hdr-enabled.", Encoding.UTF8.GetString(line.Text), StringComparison.Ordinal);
    }
}
