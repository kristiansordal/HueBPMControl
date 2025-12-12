using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using HueApi;
using HueApi.ColorConverters;
using HueApi.Models.Requests;
using Melanchall.DryWetMidi.Multimedia;
using ReactiveUI;

namespace HueHapi;

public partial class MainWindow : Window
{
    private LocalHueApi? _api;
    private MidiClockListener? _midiListener;
    private AudioBeatListener? _audioListener;
    private HueBeatController? _beatController;
    private CancellationTokenSource? _cts;
    private Channel<BeatInfo>? _beatQueue;

    public ObservableCollection<ColorItem> ColorPalette { get; } = new();

    public MainWindow()
    {
        InitializeComponent();

        // Set default bridge IP and app key
        BridgeIpTextBox.Text = "192.168.10.143";
        AppKeyTextBox.Text = "wUU0kMeUiy3KHk0u2zVnzWto3W-29qWnfBAOzvEO";

        // Add default colors
        ColorPalette.Add(new ColorItem("FF0000")); // Red
        ColorPalette.Add(new ColorItem("00FF00")); // Green
        ColorPalette.Add(new ColorItem("0000FF")); // Blue
        ColorPalette.Add(new ColorItem("FFA500")); // Orange

        ColorPaletteList.ItemsSource = ColorPalette;

        // Load MIDI and audio devices
        LoadMidiDevices();
        LoadAudioDevices();

        // Set default input mode to Audio Input
        InputModeComboBox.SelectedIndex = 1; // Audio Input

        // Wire up events
        ConnectButton.Click += OnConnectClick;
        StartButton.Click += OnStartClick;
        StopButton.Click += OnStopClick;
        AddColorButton.Click += OnAddColorClick;
        TestColorButton.Click += OnTestColorClick;
        ApplyPaletteButton.Click += OnApplyPaletteClick;
        
        // Auto-connect on startup
        Loaded += OnWindowLoaded;

        // Preset buttons
        PresetPurpleRed.PointerPressed += (s, e) => ApplyPreset(new[] { "8B00FF", "A020F0", "C71585", "DC143C", "FF1493", "FF0040", "FF0000" });
        PresetOcean.PointerPressed += (s, e) => ApplyPreset(new[] { "0047AB", "0066CC", "0080FF", "00CED1", "00E5E5", "20B2AA", "48D1CC" });
        PresetSunset.PointerPressed += (s, e) => ApplyPreset(new[] { "FF4500", "FF6347", "FF7F50", "FFA500", "FFB347", "FF8C00", "FF69B4" });
        PresetCyber.PointerPressed += (s, e) => ApplyPreset(new[] { "FF00FF", "FF00AA", "FF0088", "00FFFF", "00CCFF", "0099FF", "FF1493" });
        PresetForest.PointerPressed += (s, e) => ApplyPreset(new[] { "006400", "228B22", "32CD32", "00FF00", "7FFF00", "ADFF2F", "9ACD32" });
        PresetFire.PointerPressed += (s, e) => ApplyPreset(new[] { "8B0000", "B22222", "DC143C", "FF4500", "FF6347", "FFA500", "FFD700" });
        PresetRainbow.PointerPressed += (s, e) => ApplyPreset(new[] { "FF0000", "FF7F00", "FFFF00", "00FF00", "0000FF", "4B0082", "9400D3" });
        PresetNeon.PointerPressed += (s, e) => ApplyPreset(new[] { "39FF14", "FFFF00", "FF10F0", "00FFFF", "FF006E", "DFFF00", "BC13FE" });
    }

    private void LoadMidiDevices()
    {
        var devices = new ObservableCollection<string>();
        var inputDevices = InputDevice.GetAll();

        foreach (var device in inputDevices)
        {
            devices.Add(device.Name);
        }

        if (devices.Count == 0)
        {
            devices.Add("No MIDI devices found");
        }

        MidiDeviceComboBox.ItemsSource = devices;
        if (devices.Count > 0)
        {
            MidiDeviceComboBox.SelectedIndex = 0;
        }
    }

    private void LoadAudioDevices()
    {
        var devices = new ObservableCollection<string>();
        
        try
        {
            // Use ffmpeg to list audio devices on macOS
            // On macOS: Use BlackHole virtual audio driver for system audio capture
            // Install from: https://github.com/ExistentialAudio/BlackHole
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = "-f avfoundation -list_devices true -i \"\" 2>&1",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };

            process.Start();
            var output = process.StandardError.ReadToEnd();
            process.WaitForExit();

            // Parse device list and find input devices
            var lines = output.Split('\n');
            bool inInputSection = false;
            
            foreach (var line in lines)
            {
                if (line.Contains("AVFoundation audio devices"))
                {
                    inInputSection = true;
                }
                else if (line.Contains("AVFoundation video devices"))
                {
                    inInputSection = false;
                }
                else if (inInputSection && line.Contains("]"))
                {
                    var match = Regex.Match(line, @"\[(\d+)\] (.+)");
                    if (match.Success)
                    {
                        var index = int.Parse(match.Groups[1].Value);
                        var name = match.Groups[2].Value.Trim();
                        var deviceString = $"{index}: {name}";
                        devices.Add(deviceString);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            devices.Add($"Error loading audio devices: {ex.Message}. Make sure ffmpeg is installed (brew install ffmpeg)");
        }

        if (devices.Count == 0)
        {
            devices.Add("No audio devices found. Install ffmpeg: brew install ffmpeg");
        }

        AudioDeviceComboBox.ItemsSource = devices;
        if (devices.Count > 0)
        {
            // Try to find and select BlackHole 2ch by default
            int blackHoleIndex = -1;
            for (int i = 0; i < devices.Count; i++)
            {
                if (devices[i].Contains("BlackHole 2ch") && !devices[i].Contains("Aggregate") && !devices[i].Contains("+"))
                {
                    blackHoleIndex = i;
                    break;
                }
            }
            
            if (blackHoleIndex >= 0)
            {
                AudioDeviceComboBox.SelectedIndex = blackHoleIndex;
            }
            else
            {
                AudioDeviceComboBox.SelectedIndex = 0;
            }
        }
    }

    private void OnInputModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (InputModeComboBox.SelectedItem is ComboBoxItem item)
        {
            var mode = item.Content?.ToString();
            if (mode == "MIDI Clock")
            {
                MidiDeviceGrid.IsVisible = true;
                AudioDeviceGrid.IsVisible = false;
            }
            else
            {
                MidiDeviceGrid.IsVisible = false;
                AudioDeviceGrid.IsVisible = true;
            }
        }
    }

    private async void OnWindowLoaded(object? sender, RoutedEventArgs e)
    {
        // Auto-connect on window load
        await AutoConnectAsync();
    }

    private async void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        await AutoConnectAsync();
    }

    private async Task AutoConnectAsync()
    {
        var ip = BridgeIpTextBox.Text?.Trim();
        var key = AppKeyTextBox.Text?.Trim();

        if (string.IsNullOrWhiteSpace(ip) || string.IsNullOrWhiteSpace(key))
        {
            ConnectionStatus.Text = "Please enter Bridge IP and App Key";
            ConnectionStatus.Foreground = Brushes.Red;
            return;
        }

        try
        {
            ConnectionStatus.Text = "Connecting...";
            ConnectionStatus.Foreground = Brushes.Gray;
            
            _api = new LocalHueApi(ip, key);
            var lights = await _api.Light.GetAllAsync();

            ConnectionStatus.Text = $"Connected! Found {lights.Data.Count} lights";
            ConnectionStatus.Foreground = Brushes.Green;
            TestColorButton.IsEnabled = true;
            ApplyPaletteButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            ConnectionStatus.Text = $"Connection failed: {ex.Message}";
            ConnectionStatus.Foreground = Brushes.Red;
            TestColorButton.IsEnabled = false;
            ApplyPaletteButton.IsEnabled = false;
        }
    }

    private async void OnStartClick(object? sender, RoutedEventArgs e)
    {
        if (_api == null)
        {
            ConnectionStatus.Text = "Please connect to bridge first";
            ConnectionStatus.Foreground = Brushes.Red;
            return;
        }

        try
        {
            // Get all lights
            var lights = await _api.Light.GetAllAsync();
            var simpleLights = lights.Data
                .Select(l => new SimpleLight(l.Id.ToString(), l.Metadata?.Name ?? l.Id.ToString()))
                .ToList();

            // Get palette colors
            var palette = ColorPalette.Select(c => c.HexValue).ToList();
            var percentage = (int)LightPercentageSlider.Value;

            // Setup beat sync
            _beatQueue = Channel.CreateUnbounded<BeatInfo>();
            _beatController = new HueBeatController(_api, simpleLights, palette, percentage);
            _cts = new CancellationTokenSource();

            // Determine input mode
            var selectedMode = InputModeComboBox.SelectedItem as ComboBoxItem;
            var mode = selectedMode?.Content?.ToString();

            if (mode == "MIDI Clock")
            {
                var inputDevices = InputDevice.GetAll().ToList();
                if (inputDevices.Count == 0)
                {
                    ConnectionStatus.Text = "No MIDI devices available";
                    ConnectionStatus.Foreground = Brushes.Red;
                    return;
                }

                var selectedDeviceName = MidiDeviceComboBox.SelectedItem as string;
                if (string.IsNullOrEmpty(selectedDeviceName) || selectedDeviceName == "No MIDI devices found")
                {
                    ConnectionStatus.Text = "Please select a MIDI device";
                    ConnectionStatus.Foreground = Brushes.Red;
                    return;
                }

                _midiListener = new MidiClockListener(selectedDeviceName, _beatQueue);
            }
            else if (mode == "Audio Input")
            {
                var selectedDevice = AudioDeviceComboBox.SelectedItem as string;
                
                if (string.IsNullOrEmpty(selectedDevice) || selectedDevice.Contains("Error") || selectedDevice == "No audio devices found")
                {
                    ConnectionStatus.Text = "Please select an audio device";
                    ConnectionStatus.Foreground = Brushes.Red;
                    return;
                }

                int deviceIndex = -1;

                if (selectedDevice != null)
                {
                    // Parse device index from "X: Device Name"
                    var parts = selectedDevice.Split(':');
                    if (parts.Length > 0 && int.TryParse(parts[0], out int index))
                    {
                        deviceIndex = index;
                    }
                    else
                    {
                        ConnectionStatus.Text = "Could not parse audio device index";
                        ConnectionStatus.Foreground = Brushes.Red;
                        return;
                    }
                }

                _audioListener = new AudioBeatListener(deviceIndex, _beatQueue);
            }
            else
            {
                ConnectionStatus.Text = "Please select an input mode";
                ConnectionStatus.Foreground = Brushes.Red;
                return;
            }

            // Start pumping beats
            _ = PumpBeatsAsync(_beatQueue.Reader, _beatController, _cts.Token);

            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            ConnectionStatus.Text = $"Syncing to beats ({mode})...";
            ConnectionStatus.Foreground = Brushes.Cyan;
            Console.WriteLine($"[MainWindow] Beat sync started - Mode: {mode}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MainWindow] Failed to start: {ex.Message}");
            ConnectionStatus.Text = $"Start failed: {ex.Message}";
            ConnectionStatus.Foreground = Brushes.Red;
        }
    }

    private void OnStopClick(object? sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        _midiListener?.Dispose();
        _midiListener = null;
        _audioListener?.Dispose();
        _audioListener = null;
        _beatController = null;

        StartButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        BpmDisplay.Text = "--";
        ConnectionStatus.Text = "Stopped";
        ConnectionStatus.Foreground = Brushes.Gray;
    }

    private void OnAddColorClick(object? sender, RoutedEventArgs e)
    {
        ColorPalette.Add(new ColorItem("FFFFFF"));
    }

    private void OnRemoveColorClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is ColorItem item)
        {
            if (ColorPalette.Count > 1) // Keep at least one color
            {
                ColorPalette.Remove(item);
            }
        }
    }

    private async void ApplyPreset(string[] colors)
    {
        ColorPalette.Clear();
        foreach (var color in colors)
        {
            ColorPalette.Add(new ColorItem(color));
        }

        // Update the beat controller with the new palette if it's running
        if (_beatController != null)
        {
            var palette = ColorPalette.Select(c => c.HexValue).ToList();
            _beatController.UpdatePalette(palette);
            Console.WriteLine($"[MainWindow] Updated beat controller with new palette ({palette.Count} colors)");
        }

        // Also apply the palette to the lights immediately
        await ApplyPaletteToLightsAsync();
    }

    private async void OnColorPreviewClick(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border border && border.Tag is ColorItem item)
        {
            // Parse current color
            var currentColor = item.ColorBrush.Color;

            var dialog = new ColorPickerDialog(currentColor)
            {
                Title = "Pick a Color"
            };

            var result = await dialog.ShowDialog<bool>(this);

            if (result && dialog.SelectedColor.HasValue)
            {
                var color = dialog.SelectedColor.Value;
                var hex = $"{color.R:X2}{color.G:X2}{color.B:X2}";
                item.HexValue = hex;
            }
        }
    }

    private async Task PumpBeatsAsync(ChannelReader<BeatInfo> reader, HueBeatController controller, CancellationToken token)
    {
        try
        {
            while (await reader.WaitToReadAsync(token))
            {
                while (reader.TryRead(out var beat))
                {
                    await controller.OnBeatAsync(beat, token);

                    // Update BPM display on UI thread
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        BpmDisplay.Text = $"{beat.Bpm:F1}";
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation
        }
    }

    private async void OnTestColorClick(object? sender, RoutedEventArgs e)
    {
        if (_api == null)
        {
            ConnectionStatus.Text = "Please connect to bridge first";
            ConnectionStatus.Foreground = Brushes.Red;
            return;
        }

        try
        {
            // Open color picker dialog
            var dialog = new ColorPickerDialog(Colors.White)
            {
                Title = "Choose Color for All Lights"
            };

            var result = await dialog.ShowDialog<bool>(this);

            if (!result || !dialog.SelectedColor.HasValue)
            {
                return;
            }

            var color = dialog.SelectedColor.Value;
            var hex = $"{color.R:X2}{color.G:X2}{color.B:X2}";

            // Get all lights
            var lightsResponse = await _api.Light.GetAllAsync();
            var lights = lightsResponse.Data;

            if (lights.Count == 0)
            {
                ConnectionStatus.Text = "No lights found";
                ConnectionStatus.Foreground = Brushes.Orange;
                return;
            }

            // Convert RGB to XY
            var (x, y) = RgbToXy(color.R, color.G, color.B);

            // Update all lights
            ConnectionStatus.Text = $"Setting {lights.Count} lights to color...";
            ConnectionStatus.Foreground = Brushes.Cyan;

            var update = new UpdateLight().TurnOn().SetColor(x, y);
            
            var updateTasks = lights.Select(light => 
                _api.Light.UpdateAsync(light.Id, update)
            );

            await Task.WhenAll(updateTasks);

            ConnectionStatus.Text = $"Successfully set {lights.Count} lights to color!";
            ConnectionStatus.Foreground = Brushes.Green;
        }
        catch (Exception ex)
        {
            ConnectionStatus.Text = $"Failed to set lights: {ex.Message}";
            ConnectionStatus.Foreground = Brushes.Red;
        }
    }

    private async void OnApplyPaletteClick(object? sender, RoutedEventArgs e)
    {
        await ApplyPaletteToLightsAsync();
    }

    private async Task ApplyPaletteToLightsAsync()
    {
        if (_api == null)
        {
            ConnectionStatus.Text = "Please connect to bridge first";
            ConnectionStatus.Foreground = Brushes.Red;
            return;
        }

        if (ColorPalette.Count == 0)
        {
            ConnectionStatus.Text = "Please add at least one color to the palette";
            ConnectionStatus.Foreground = Brushes.Orange;
            return;
        }

        try
        {
            // Get all lights
            var lightsResponse = await _api.Light.GetAllAsync();
            var lights = lightsResponse.Data.ToList();

            if (lights.Count == 0)
            {
                ConnectionStatus.Text = "No lights found";
                ConnectionStatus.Foreground = Brushes.Orange;
                return;
            }

            // Get palette colors
            var paletteColors = ColorPalette.Select(c => c.HexValue).ToList();

            // Update status
            ConnectionStatus.Text = $"Applying palette to {lights.Count} lights...";
            ConnectionStatus.Foreground = Brushes.Cyan;

            // Assign each color to a unique light, cycling through colors if needed
            var updateTasks = new List<Task>();

            for (int i = 0; i < lights.Count; i++)
            {
                var light = lights[i];
                var colorHex = paletteColors[i % paletteColors.Count]; // Cycle through colors

                // Parse hex color
                var hex = colorHex.Replace("#", "");
                if (hex.Length == 6)
                {
                    var r = Convert.ToByte(hex.Substring(0, 2), 16);
                    var g = Convert.ToByte(hex.Substring(2, 2), 16);
                    var b = Convert.ToByte(hex.Substring(4, 2), 16);

                    // Convert RGB to XY
                    var (x, y) = RgbToXy(r, g, b);

                    // Create update request
                    var update = new UpdateLight().TurnOn().SetColor(x, y);
                    updateTasks.Add(_api.Light.UpdateAsync(light.Id, update));
                }
            }

            await Task.WhenAll(updateTasks);

            ConnectionStatus.Text = $"Successfully applied palette to {lights.Count} lights!";
            ConnectionStatus.Foreground = Brushes.Green;
        }
        catch (Exception ex)
        {
            ConnectionStatus.Text = $"Failed to apply palette: {ex.Message}";
            ConnectionStatus.Foreground = Brushes.Red;
        }
    }

    private static (double x, double y) RgbToXy(byte r, byte g, byte b)
    {
        // Normalize RGB values (0-255 to 0-1)
        var red = r / 255.0;
        var green = g / 255.0;
        var blue = b / 255.0;

        // Apply gamma correction
        red = (red > 0.04045) ? Math.Pow((red + 0.055) / 1.055, 2.4) : (red / 12.92);
        green = (green > 0.04045) ? Math.Pow((green + 0.055) / 1.055, 2.4) : (green / 12.92);
        blue = (blue > 0.04045) ? Math.Pow((blue + 0.055) / 1.055, 2.4) : (blue / 12.92);

        // Convert to XYZ (using standard RGB to XYZ matrix)
        var X = red * 0.649926 + green * 0.103455 + blue * 0.197109;
        var Y = red * 0.234327 + green * 0.743075 + blue * 0.022598;
        var Z = red * 0.000000 + green * 0.053077 + blue * 1.035763;

        // Calculate xy
        var sum = X + Y + Z;
        if (sum == 0)
            return (0.0, 0.0);

        var x = X / sum;
        var y = Y / sum;

        return (x, y);
    }

}

public class ColorItem : ReactiveObject
{
    private string _hexValue;

    public ColorItem(string hexValue)
    {
        _hexValue = hexValue;
    }

    public string HexValue
    {
        get => _hexValue;
        set
        {
            this.RaiseAndSetIfChanged(ref _hexValue, value.Replace("#", "").ToUpper());
            this.RaisePropertyChanged(nameof(ColorBrush));
        }
    }

    public SolidColorBrush ColorBrush
    {
        get
        {
            try
            {
                var hex = HexValue.Replace("#", "");
                if (hex.Length == 6)
                {
                    return new SolidColorBrush(Color.FromRgb(
                        Convert.ToByte(hex.Substring(0, 2), 16),
                        Convert.ToByte(hex.Substring(2, 2), 16),
                        Convert.ToByte(hex.Substring(4, 2), 16)
                    ));
                }
            }
            catch { }
            return new SolidColorBrush(Colors.White);
        }
    }
}
