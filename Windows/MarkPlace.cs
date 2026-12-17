namespace Airglide;

// A mark dragged out of the way, off a browser's tabs for example, is kept there for its display and comes back
// there on the next launch. Reset Position puts it back at the top center.
sealed partial class Bar
{
    string PlaceKey => "markPlace " + Forms.Screen.FromRectangle(desktop.Screen).DeviceName;

    void RememberPlace()
    {
        if (this != primary) return;
        if (dock is null or PanelDock.TopCenter) UserDefaults.Standard.RemoveObject(PlaceKey);
        else UserDefaults.Standard.Set(dock.Encode(),PlaceKey);
    }

    void RestorePlace()
    {
        if (this != primary) return;
        dock = UserDefaults.Standard.String(PlaceKey) is { } saved ? PanelDock.Decode(saved) : null;
    }
}
