using Brutal.GlfwApi;

namespace RimClone.Engine.UI;

internal readonly record struct ScreenResolution(int Width, int Height)
{
    public bool IsValid => Width > 0 && Height > 0;

    public override string ToString() => $"{Width} × {Height}";
}

internal static unsafe class DisplayModeCatalog
{
    public static ScreenResolution[] GetPrimaryMonitorModes(out ScreenResolution desktopResolution)
    {
        desktopResolution = default;

        ReadOnlySpan<GlfwMonitor> monitors = Glfw.GetMonitors();
        if (monitors.IsEmpty)
            return [];

        GlfwMonitor monitor = Glfw.PrimaryMonitor;
        ReadOnlySpan<GlfwVidMode> modes = monitor.VideoModes;

        var unique = new HashSet<ScreenResolution>();
        var resolutions = new List<ScreenResolution>(modes.Length);

        foreach (GlfwVidMode mode in modes)
        {
            var resolution = new ScreenResolution(mode.Width, mode.Height);
            if (resolution.IsValid && unique.Add(resolution))
                resolutions.Add(resolution);
        }

        GlfwVidMode* currentMode = Glfw.PInvoke.GetVideoMode(monitor);
        if (currentMode != null)
        {
            desktopResolution = new ScreenResolution(currentMode->Width, currentMode->Height);
            if (desktopResolution.IsValid && unique.Add(desktopResolution))
                resolutions.Add(desktopResolution);
        }

        resolutions.Sort(static (left, right) =>
        {
            long leftArea = (long)left.Width * left.Height;
            long rightArea = (long)right.Width * right.Height;

            int areaCompare = leftArea.CompareTo(rightArea);
            return areaCompare != 0 ? areaCompare : left.Width.CompareTo(right.Width);
        });

        return resolutions.ToArray();
    }

    public static void ValidateSettings(
        EngineSettings settings,
        ScreenResolution[] supportedResolutions,
        ScreenResolution desktopResolution)
    {
        settings.Normalize();

        if (supportedResolutions.Length == 0)
        {
            Console.Error.WriteLine("Display modes unavailable; saved window size was kept.");
            return;
        }

        var requested = new ScreenResolution(settings.WindowWidth, settings.WindowHeight);
        if (Array.IndexOf(supportedResolutions, requested) >= 0)
            return;

        ScreenResolution fallback = desktopResolution.IsValid
            ? desktopResolution
            : FindSafeFallback(supportedResolutions);

        settings.WindowWidth = fallback.Width;
        settings.WindowHeight = fallback.Height;

        Console.WriteLine(
            $"Saved resolution {requested} is not supported by the primary monitor. " +
            $"Using {fallback} instead.");
    }

    private static ScreenResolution FindSafeFallback(ScreenResolution[] supportedResolutions)
    {
        var preferred = new ScreenResolution(1600, 900);
        if (Array.IndexOf(supportedResolutions, preferred) >= 0)
            return preferred;

        int bestIndex = 0;
        long bestDistance = long.MaxValue;

        for (int i = 0; i < supportedResolutions.Length; i++)
        {
            ScreenResolution resolution = supportedResolutions[i];
            long distance =
                Math.Abs((long)resolution.Width - preferred.Width) +
                Math.Abs((long)resolution.Height - preferred.Height);

            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestIndex = i;
            }
        }

        return supportedResolutions[bestIndex];
    }
}
