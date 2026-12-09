using Brutal.ImGuiApi;
using Brutal.Numerics;

namespace RimClone.Engine.UI;

internal enum MainMenuAction : byte
{
    None,
    Resume,
    OpenSettings,
    Exit
}

internal sealed class MainMenuPanel
{
    private bool _isOpen;
    private bool _toggleRequested;

    public bool IsOpen => _isOpen || _toggleRequested;

    public void Toggle() => _toggleRequested = true;

    public MainMenuAction Draw(int2 viewportSize)
    {
        if (ImGui.BeginMainMenuBar())
        {
            ImGui.Text("RIMCLONE"u8);
            ImGui.SameLine();

            if (ImGui.Button("Menu"u8))
                _toggleRequested = true;

            ImGui.EndMainMenuBar();
        }

        bool openRequested = false;
        bool closeRequested = false;

        if (_toggleRequested)
        {
            _toggleRequested = false;

            if (_isOpen)
                closeRequested = true;
            else
                openRequested = true;
        }

        if (openRequested)
        {
            ImGui.OpenPopup("Main Menu"u8);
            _isOpen = true;
        }

        ImGui.SetNextWindowPos(
            new float2(viewportSize.X * 0.5f, viewportSize.Y * 0.5f),
            ImGuiCond.Appearing,
            new float2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new float2(360.0f, 285.0f), ImGuiCond.Appearing);

        if (!ImGui.BeginPopupModal(
                "Main Menu"u8,
                ref _isOpen,
                ImGuiWindowFlags.NoResize |
                ImGuiWindowFlags.NoMove |
                ImGuiWindowFlags.NoCollapse |
                ImGuiWindowFlags.NoSavedSettings |
                ImGuiWindowFlags.NoDocking))
        {
            _isOpen = false;
            return MainMenuAction.None;
        }

        MainMenuAction action = MainMenuAction.None;

        if (closeRequested)
        {
            ImGui.CloseCurrentPopup();
            _isOpen = false;
        }
        else
        {
            ImGui.Text("RIMCLONE ENGINE"u8);
            ImGui.Separator();
            ImGui.Text("Paused"u8);
            ImGui.Spacing();

            if (ImGui.Button("Resume"u8, new float2(320.0f, 38.0f)))
                action = MainMenuAction.Resume;

            if (ImGui.Button("Settings"u8, new float2(320.0f, 38.0f)))
                action = MainMenuAction.OpenSettings;

            if (ImGui.Button("Exit"u8, new float2(320.0f, 38.0f)))
                action = MainMenuAction.Exit;

            ImGui.Spacing();
            ImGui.Text("Press ESC to close this menu."u8);
        }

        if (action != MainMenuAction.None)
        {
            ImGui.CloseCurrentPopup();
            _isOpen = false;
        }

        ImGui.EndPopup();
        return action;
    }
}
