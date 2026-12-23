using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;

namespace SqlPlanViz.Common;

/// <summary>Has a screen reader read out an element that sets AutomationProperties.LiveSetting.</summary>
public static class LiveRegion
{
    public static void Announce(UIElement element) =>
        FrameworkElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
}
