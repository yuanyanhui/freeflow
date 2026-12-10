using System;
using System.Windows;
using System.Windows.Input;
using FreeFlow.Services;

namespace FreeFlow.Views;

public partial class SettingsWindow : Window
{
    private readonly CredentialService _credentialService;
    private readonly SettingsService _settingsService;

    private static readonly string[] HotkeyValues = { "winj", "rightalt", "capslock", "f9" };

    public SettingsWindow(CredentialService credentialService, SettingsService settingsService)
    {
        InitializeComponent();
        _credentialService = credentialService;
        _settingsService = settingsService;

        LoadSettings();
    }

    private void LoadSettings()
    {
        ApiKeyBox.Password = _credentialService.GetApiKey() ?? "";

        var devices = AudioRecorderService.GetInputDevices();
        MicComboBox.ItemsSource = devices;
        int savedMic = _settingsService.CurrentSettings.SelectedMicrophoneIndex;
        MicComboBox.SelectedIndex = devices.Length == 0
            ? -1
            : Math.Clamp(savedMic, 0, devices.Length - 1);

        int hotkeyIndex = Array.IndexOf(HotkeyValues, _settingsService.CurrentSettings.Hotkey);
        HotkeyComboBox.SelectedIndex = hotkeyIndex >= 0 ? hotkeyIndex : 0;

        VocabularyBox.Text = _settingsService.CurrentSettings.CustomVocabulary;
        PostProcessingCheckBox.IsChecked = _settingsService.CurrentSettings.IsPostProcessingEnabled;
        LaunchAtLoginCheckBox.IsChecked = StartupService.IsEnabled();
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var apiKey = ApiKeyBox.Password.Trim();

            if (!string.IsNullOrEmpty(apiKey))
            {
                bool valid = await GroqClient.ValidateApiKeyAsync(apiKey);
                if (!valid)
                {
                    var choice = MessageBox.Show(
                        "That API key could not be validated against Groq (it may be invalid, or you may be offline). Save it anyway?",
                        "FreeFlow", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (choice == MessageBoxResult.No) return;
                }
            }

            _credentialService.SaveApiKey(apiKey);

            // Never persist -1 / out-of-range (previously crashed the next recording).
            _settingsService.CurrentSettings.SelectedMicrophoneIndex =
                MicComboBox.SelectedIndex >= 0 ? MicComboBox.SelectedIndex : 0;
            int hotkeyIndex = HotkeyComboBox.SelectedIndex;
            _settingsService.CurrentSettings.Hotkey =
                hotkeyIndex >= 0 && hotkeyIndex < HotkeyValues.Length ? HotkeyValues[hotkeyIndex] : "winj";
            _settingsService.CurrentSettings.CustomVocabulary = VocabularyBox.Text;
            _settingsService.CurrentSettings.IsPostProcessingEnabled = PostProcessingCheckBox.IsChecked ?? true;
            _settingsService.Save();

            try
            {
                StartupService.SetEnabled(LaunchAtLoginCheckBox.IsChecked == true);
            }
            catch (Exception ex)
            {
                LogService.Write(ex, "Failed to update launch-at-login setting");
                MessageBox.Show("Settings saved, but launch-at-login could not be updated.", "FreeFlow",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            this.Close();
        }
        catch (Exception ex)
        {
            LogService.Write(ex, "Failed to save settings");
            MessageBox.Show($"Could not save settings: {ex.Message}", "FreeFlow",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            SaveButton.IsEnabled = true;
        }
    }
}
