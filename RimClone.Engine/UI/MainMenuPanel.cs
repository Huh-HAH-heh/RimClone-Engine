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
            if (ImGui.Button("Меню"u8))
                _toggleRequested = true;

            ImGui.EndMainMenuBar();
        }

        bool closeRequested = false;

        if (_toggleRequested)
        {
            _toggleRequested = false;

            if (_isOpen)
                closeRequested = true;
            else
            {
                ImGui.OpenPopup("Меню"u8);
                _isOpen = true;
            }
        }

        ImGui.SetNextWindowPos(
            new float2(viewportSize.X * 0.5f, viewportSize.Y * 0.5f),
            ImGuiCond.Appearing,
            new float2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new float2(300.0f, 175.0f), ImGuiCond.Appearing);

        if (!ImGui.BeginPopupModal(
                "Меню"u8,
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
            if (ImGui.Button("Продолжить"u8))
                action = MainMenuAction.Resume;

            if (ImGui.Button("Настройки"u8))
                action = MainMenuAction.OpenSettings;

            if (ImGui.Button("Выход"u8))
                action = MainMenuAction.Exit;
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
