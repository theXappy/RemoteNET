using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace RemoteNET.Processes;

/// <summary>
/// Windows draws the frame of Store apps in ApplicationFrameHost, so those apps seem to have no window of their own.
/// This finds the process that each one really runs in
/// </summary>
internal static class HostedWindows
{
    private delegate bool Callback(nint window, nint parameter);

    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback callback, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, Callback callback, nint parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int size);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    private static string ClassOf(nint window)
    {
        StringBuilder name = new(256);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    private static string TextOf(nint window)
    {
        StringBuilder text = new(512);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }

    /// <summary>Titles by the id of the app's own process</summary>
    public static Dictionary<int, string> Titles()
    {
        Dictionary<int, string> titles = new();
        void Add(nint window, string title)
        {
            GetWindowThreadProcessId(window, out uint process);
            if (title is not ("" or "DesktopWindowXamlSource")) // The second is what Windows calls parts of its own
                titles.TryAdd((int)process, title);
        }
        List<nint> apart = new();
        EnumWindows((window, _) =>
        {
            string type = ClassOf(window);
            // While an app is minimized, its window isn't inside the frame
            if (type == "Windows.UI.Core.CoreWindow")
                apart.Add(window);
            else if (type == "ApplicationFrameWindow")
            {
                string title = TextOf(window);
                EnumChildWindows(window, (child, _) =>
                {
                    if (ClassOf(child) == "Windows.UI.Core.CoreWindow")
                        Add(child, title);
                    return true;
                }, 0);
            }
            return true;
        }, 0);
        foreach (nint window in apart)
            Add(window, TextOf(window));
        return titles;
    }
}
