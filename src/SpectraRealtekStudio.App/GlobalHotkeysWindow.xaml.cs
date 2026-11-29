using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SpectraRealtekStudio.Core.Models;

namespace SpectraRealtekStudio.App;

public partial class GlobalHotkeysWindow : Window
{
    private readonly GlobalHotkeyBinding[] _bindings;
    private readonly TextBlock[] _labels;
    private readonly Button[] _setButtons;
    private int _capturingSlot = -1;

    public bool GlobalHotkeysEnabledResult { get; private set; }
    public GlobalHotkeyBinding HotkeyToggleEqResult => _bindings[0];
    public GlobalHotkeyBinding HotkeyNextPresetResult => _bindings[1];
    public GlobalHotkeyBinding HotkeyToggleLoudnessResult => _bindings[2];
    public GlobalHotkeyBinding HotkeyToggleKaraokeResult => _bindings[3];

    public GlobalHotkeysWindow(AppUserSettings currentSettings)
    {
        InitializeComponent();

        _bindings = new[]
        {
            (currentSettings.HotkeyToggleEq ?? GlobalHotkeyBinding.CreateDefault(0x45u)).Clone(),
            (currentSettings.HotkeyNextPreset ?? GlobalHotkeyBinding.CreateDefault(0x4Eu)).Clone(),
            (currentSettings.HotkeyToggleLoudness ?? GlobalHotkeyBinding.CreateDefault(0x4Cu)).Clone(),
            (currentSettings.HotkeyToggleKaraoke ?? GlobalHotkeyBinding.CreateDefault(0x4Bu)).Clone()
        };

        _labels = new[] { TxtBindEq, TxtBindPreset, TxtBindLoudness, TxtBindKaraoke };
        _setButtons = new[] { BtnSetEq, BtnSetPreset, BtnSetLoudness, BtnSetKaraoke };

        ChkEnableHotkeys.IsChecked = currentSettings.GlobalHotkeysEnabled;
        RefreshUi();
    }

    private void ChkEnableHotkeys_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;
        CancelCapture();
        RefreshUi();
    }

    private void BtnCapture_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string s || !int.TryParse(s, out int slot))
            return;

        if (_capturingSlot == slot)
        {
            CancelCapture();
            RefreshUi();
            return;
        }

        _capturingSlot = slot;
        ChkEnableHotkeys.IsChecked = true;
        RefreshUi();
        TxtHintBanner.Foreground = (Brush)FindResource("Cyan");
        TxtHintBanner.Text = "Listening... Press your desired key combination now (e.g., Ctrl+Shift+Alt+E or Ctrl+Shift+F9). Press Esc to cancel.";
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string s || !int.TryParse(s, out int slot))
            return;

        CancelCapture();
        _bindings[slot].Enabled = false;
        _bindings[slot].VirtualKey = 0;
        RefreshUi();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingSlot < 0)
            return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        e.Handled = true;

        if (key == Key.Escape)
        {
            CancelCapture();
            RefreshUi();
            return;
        }

        // Ignore standalone modifier key presses until the main key is struck
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        ModifierKeys mods = Keyboard.Modifiers;
        uint winMods = 0;
        if ((mods & ModifierKeys.Control) != 0) winMods |= GlobalHotkeyBinding.ModControl;
        if ((mods & ModifierKeys.Shift) != 0) winMods |= GlobalHotkeyBinding.ModShift;
        if ((mods & ModifierKeys.Alt) != 0) winMods |= GlobalHotkeyBinding.ModAlt;
        if ((mods & ModifierKeys.Windows) != 0) winMods |= GlobalHotkeyBinding.ModWin;

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0)
            return;

        // Require at least one modifier key (unless using a function key F1-F24) so normal typing keys are never hijacked
        bool isFunctionKey = vk >= 0x70 && vk <= 0x87;
        if (winMods == 0 && !isFunctionKey)
        {
            TxtHintBanner.Foreground = (Brush)FindResource("Amber");
            TxtHintBanner.Text = "Please include at least one modifier key (such as Ctrl+Shift or Ctrl+Shift+Alt) so normal typing isn't blocked.";
            return;
        }

        _bindings[_capturingSlot].Enabled = true;
        _bindings[_capturingSlot].Modifiers = winMods;
        _bindings[_capturingSlot].VirtualKey = (uint)vk;

        _capturingSlot = -1;
        RefreshUi();
    }

    private void CancelCapture()
    {
        _capturingSlot = -1;
    }

    private void RefreshUi()
    {
        bool masterOn = ChkEnableHotkeys.IsChecked == true;
        GridHotkeyRows.Opacity = masterOn ? 1.0 : 0.55;

        bool anyAltGrRisk = false;
        for (int i = 0; i < 4; i++)
        {
            bool capturing = _capturingSlot == i;
            if (capturing)
            {
                _labels[i].Text = "Press keys...";
                _labels[i].Foreground = (Brush)FindResource("Amber");
                _setButtons[i].Content = "Cancel";
            }
            else
            {
                _labels[i].Text = _bindings[i].DisplayText;
                _labels[i].Foreground = _bindings[i].IsAssigned
                    ? (_bindings[i].UsesAltGrConflictModifiers ? (Brush)FindResource("Amber") : (Brush)FindResource("Cyan"))
                    : (Brush)FindResource("Muted");
                _setButtons[i].Content = "Set Key...";
            }

            if (masterOn && _bindings[i].UsesAltGrConflictModifiers)
                anyAltGrRisk = true;
        }

        if (_capturingSlot < 0)
        {
            if (anyAltGrRisk)
            {
                TxtHintBanner.Foreground = (Brush)FindResource("Amber");
                TxtHintBanner.Text = "⚠ Warning: Plain Ctrl+Alt matches AltGr on Polish / European keyboards and may block accented characters (ę, ń, ł, €). Adding Shift (Ctrl+Shift+Alt) avoids all conflicts.";
            }
            else if (!masterOn)
            {
                TxtHintBanner.Foreground = (Brush)FindResource("Green");
                TxtHintBanner.Text = "✓ Global Hotkeys are OFF — zero keyboard shortcuts are registered anywhere in Windows.";
            }
            else
            {
                TxtHintBanner.Foreground = (Brush)FindResource("Muted");
                TxtHintBanner.Text = "Tip: Click 'Set Key...' to customize any shortcut, or 'Clear' to disable an individual action.";
            }
        }
    }

    private void BtnResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        CancelCapture();
        _bindings[0] = GlobalHotkeyBinding.CreateDefault(0x45u);
        _bindings[1] = GlobalHotkeyBinding.CreateDefault(0x4Eu);
        _bindings[2] = GlobalHotkeyBinding.CreateDefault(0x4Cu);
        _bindings[3] = GlobalHotkeyBinding.CreateDefault(0x4Bu);
        RefreshUi();
    }

    private void BtnDisableAll_Click(object sender, RoutedEventArgs e)
    {
        CancelCapture();
        ChkEnableHotkeys.IsChecked = false;
        RefreshUi();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        CancelCapture();
        GlobalHotkeysEnabledResult = ChkEnableHotkeys.IsChecked == true;
        DialogResult = true;
        Close();
    }
}
