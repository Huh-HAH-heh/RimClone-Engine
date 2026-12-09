using Brutal.ImGuiApi;
using Brutal.Numerics;

namespace RimClone.Engine.UI;

internal static class UiTheme
{
    private const int ColorCount = 31;
    private const int StyleVarCount = 10;

    public static void Initialize()
    {
        ImGui.StyleColorsDark();

        string fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        string[] candidates =
        [
            Path.Combine(fonts, "segoeui.ttf"),
            Path.Combine(fonts, "tahoma.ttf"),
            Path.Combine(fonts, "arial.ttf"),
            Path.Combine(fonts, "calibri.ttf"),
            "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
            "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf",
            "/System/Library/Fonts/Supplemental/Arial.ttf"
        ];

        string? fontPath = null;
        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                fontPath = candidate;
                break;
            }
        }

        if (fontPath is null)
            throw new FileNotFoundException(
                "A system TTF font with Cyrillic support was not found. Install Segoe UI, Tahoma or Arial.");

        ImGuiIOPtr io = ImGui.GetIO();
        io.FontDefault = io.Fonts.AddFontFromFileTTF(fontPath, 17f);
        Console.WriteLine($"UI font loaded: {fontPath}");
    }

    public static void Push()
    {
        ImGui.PushStyleColor(ImGuiCol.Text, new float4(0.91f, 0.93f, 0.96f, 1f));
        ImGui.PushStyleColor(ImGuiCol.TextDisabled, new float4(0.53f, 0.58f, 0.65f, 1f));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new float4(16f / 255f, 21f / 255f, 29f / 255f, 0.99f));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new float4(19f / 255f, 25f / 255f, 34f / 255f, 0.65f));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, new float4(18f / 255f, 24f / 255f, 33f / 255f, 0.99f));
        ImGui.PushStyleColor(ImGuiCol.Border, new float4(83f / 255f, 96f / 255f, 113f / 255f, 0.75f));

        ImGui.PushStyleColor(ImGuiCol.FrameBg, new float4(26f / 255f, 34f / 255f, 45f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, new float4(36f / 255f, 49f / 255f, 64f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, new float4(43f / 255f, 59f / 255f, 78f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.TitleBg, new float4(13f / 255f, 18f / 255f, 25f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.TitleBgActive, new float4(20f / 255f, 28f / 255f, 38f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.MenuBarBg, new float4(20f / 255f, 27f / 255f, 36f / 255f, 1f));

        ImGui.PushStyleColor(ImGuiCol.ScrollbarBg, new float4(14f / 255f, 19f / 255f, 26f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrab, new float4(50f / 255f, 62f / 255f, 79f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrabHovered, new float4(66f / 255f, 86f / 255f, 108f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrabActive, new float4(78f / 255f, 101f / 255f, 128f / 255f, 1f));

        ImGui.PushStyleColor(ImGuiCol.CheckMark, new float4(0.40f, 0.67f, 0.82f, 1f));
        ImGui.PushStyleColor(ImGuiCol.SliderGrab, new float4(0.34f, 0.60f, 0.75f, 1f));
        ImGui.PushStyleColor(ImGuiCol.SliderGrabActive, new float4(0.43f, 0.73f, 0.87f, 1f));
        ImGui.PushStyleColor(ImGuiCol.Button, new float4(28f / 255f, 36f / 255f, 47f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new float4(48f / 255f, 60f / 255f, 76f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new float4(57f / 255f, 70f / 255f, 87f / 255f, 1f));

        ImGui.PushStyleColor(ImGuiCol.Header, new float4(28f / 255f, 36f / 255f, 47f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, new float4(48f / 255f, 60f / 255f, 76f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, new float4(57f / 255f, 70f / 255f, 87f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.Separator, new float4(59f / 255f, 72f / 255f, 90f / 255f, 0.70f));
        ImGui.PushStyleColor(ImGuiCol.SeparatorHovered, new float4(80f / 255f, 130f / 255f, 160f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.SeparatorActive, new float4(90f / 255f, 160f / 255f, 190f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ResizeGrip, new float4(0.30f, 0.55f, 0.68f, 0.25f));
        ImGui.PushStyleColor(ImGuiCol.ResizeGripHovered, new float4(0.35f, 0.64f, 0.78f, 0.70f));
        ImGui.PushStyleColor(ImGuiCol.ResizeGripActive, new float4(0.40f, 0.70f, 0.84f, 0.95f));

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new float2(14f, 12f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 7f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 5f);
        ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new float2(10f, 7f));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new float2(10f, 8f));
        ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.GrabRounding, 4f);
        ImGui.PushStyleVar(ImGuiStyleVar.ButtonTextAlign, new float2(0.5f, 0.5f));
    }

    public static void Pop()
    {
        ImGui.PopStyleVar(StyleVarCount);
        ImGui.PopStyleColor(ColorCount);
    }
}
