using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace TwoSpeakers;

/// <summary>A glyph from the icon font, hidden from screen readers, which would read out its private-use character.</summary>
public sealed class Icon : TextBlock
{
    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}
