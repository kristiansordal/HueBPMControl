using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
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
using HueApi.Entertainment;
using HueApi.Entertainment.Models;
using HueApi.Entertainment.Extensions;
using Melanchall.DryWetMidi.Multimedia;
using ReactiveUI;

namespace HueHapi;

public partial class MainWindow : Window
{
    private LocalHueApi? _api;
    private StreamingHueClient? _streamingClient;
    private StreamingGroup? _streamingGroup;
    private MidiClockListener? _midiListener;
    private AudioBeatListener? _audioListener;
    private EntertainmentBeatController? _beatController;
    private CancellationTokenSource? _cts;
    private Channel<BeatInfo>? _beatQueue;
    private const string EntertainmentAreaId = "7233a85c-d7e7-4c35-9798-5a9acdd7fe10"; // iLightShow#iOS

    // IKEA lamp (non-entertainment, uses REST API)
    private List<Guid> _nonEntertainmentLightIds = new();
    private int _ikeaBeatCounter = 0;
    private const int IKEA_UPDATE_INTERVAL = 4; // Update every N beats
    private readonly Random _ikeaRandom = new();

    // Tap tempo state
    private readonly List<double> _tapTimestamps = new();
    private readonly Stopwatch _tapStopwatch = new();
    private bool _isTapping = false;
    private double? _lockedBpm = null;
    private CancellationTokenSource? _bpmTimerCts;
    private int _beatIndex = 0;

    // Preset palettes for cycling
    private readonly List<PresetPalette> _presetPalettes = new();
    private int _currentPresetIndex = 0;

    public ObservableCollection<ColorItem> ColorPalette { get; } = new();

    public MainWindow()
    {
        InitializeComponent();

        // Load saved settings (bridge IP, app key, client key)
        // These keys don't expire - you only need to generate them once!
        var settings = AppSettings.Load();
        BridgeIpTextBox.Text = !string.IsNullOrWhiteSpace(settings.BridgeIp) ? settings.BridgeIp : "192.168.10.143";
        AppKeyTextBox.Text = settings.AppKey ?? "";
        ClientKeyTextBox.Text = settings.ClientKey ?? "";

        if (!string.IsNullOrWhiteSpace(settings.AppKey) && !string.IsNullOrWhiteSpace(settings.ClientKey))
        {
            Console.WriteLine($"[MainWindow] Loaded saved settings (keys don't expire - reuse them!)");
        }

        // Initialize preset palettes for cycling
        _presetPalettes.Add(new PresetPalette("Purple → Red", new[] { "8B00FF", "A020F0", "C71585", "DC143C", "FF1493", "FF0040", "FF0000" }));
        _presetPalettes.Add(new PresetPalette("Ocean Vibes", new[] { "0047AB", "0066CC", "0080FF", "00CED1", "00E5E5", "20B2AA", "48D1CC" }));
        _presetPalettes.Add(new PresetPalette("Sunset", new[] { "FF4500", "FF6347", "FF7F50", "FFA500", "FFB347", "FF8C00", "FF69B4" }));
        _presetPalettes.Add(new PresetPalette("Cyberpunk", new[] { "FF00FF", "FF00AA", "FF0088", "00FFFF", "00CCFF", "0099FF", "FF1493" }));
        _presetPalettes.Add(new PresetPalette("Forest", new[] { "006400", "228B22", "32CD32", "00FF00", "7FFF00", "ADFF2F", "9ACD32" }));
        _presetPalettes.Add(new PresetPalette("Fire", new[] { "8B0000", "B22222", "DC143C", "FF4500", "FF6347", "FFA500", "FFD700" }));

        // Add default colors (start with first preset)
        foreach (var color in _presetPalettes[0].Colors)
        {
            ColorPalette.Add(new ColorItem(color));
        }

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
        GenerateClientKeyButton.Click += OnGenerateClientKeyClick;
        
        // Auto-connect on startup
        Loaded += OnWindowLoaded;

        // Tap tempo - listen for Shift key presses
        KeyDown += OnKeyDown;
        KeyUp += OnKeyUp;
        _tapStopwatch.Start();

        // Preset buttons
        PresetPurpleRed.PointerPressed += (s, e) => ApplyPreset(new[] { "8B00FF", "A020F0", "C71585", "DC143C", "FF1493", "FF0040", "FF0000" });
        PresetOcean.PointerPressed += (s, e) => ApplyPreset(new[] { "0047AB", "0066CC", "0080FF", "00CED1", "00E5E5", "20B2AA", "48D1CC" });
        PresetSunset.PointerPressed += (s, e) => ApplyPreset(new[] { "FF4500", "FF6347", "FF7F50", "FFA500", "FFB347", "FF8C00", "FF69B4" });
        PresetCyber.PointerPressed += (s, e) => ApplyPreset(new[] { "FF00FF", "FF00AA", "FF0088", "00FFFF", "00CCFF", "0099FF", "FF1493" });
        PresetForest.PointerPressed += (s, e) => ApplyPreset(new[] { "006400", "228B22", "32CD32", "00FF00", "7FFF00", "ADFF2F", "9ACD32" });
        PresetFire.PointerPressed += (s, e) => ApplyPreset(new[] { "8B0000", "B22222", "DC143C", "FF4500", "FF6347", "FFA500", "FFD700" });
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

    private async void OnGenerateClientKeyClick(object? sender, RoutedEventArgs e)
    {
        var ip = BridgeIpTextBox.Text?.Trim();
        
        if (string.IsNullOrWhiteSpace(ip))
        {
            ConnectionStatus.Text = "Please enter Bridge IP first";
            ConnectionStatus.Foreground = Brushes.Red;
            return;
        }

        try
        {
            GenerateClientKeyButton.IsEnabled = false;
            ConnectionStatus.Text = "Press the link button on your Hue Bridge now, then wait...";
            ConnectionStatus.Foreground = Brushes.Gray;

            // Wait 2 seconds to give user time to press the button
            await Task.Delay(2000);

            // Create HttpClient that ignores SSL certificate errors (Hue bridge uses self-signed certs)
            var httpClientHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
            };
            
            using var httpClient = new HttpClient(httpClientHandler);
            httpClient.Timeout = TimeSpan.FromSeconds(5);

            var requestBody = new
            {
                devicetype = "hue-hapi#macos",
                generateclientkey = true
            };

            var json = JsonSerializer.Serialize(requestBody);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var url = $"http://{ip}/api";
            Console.WriteLine($"[MainWindow] Sending registration request to {url}...");
            
            var response = await httpClient.PostAsync(url, content);
            var responseText = await response.Content.ReadAsStringAsync();
            
            Console.WriteLine($"[MainWindow] Bridge response: {responseText}");

            // Parse the response
            var responseArray = JsonSerializer.Deserialize<JsonElement[]>(responseText);
            
            if (responseArray != null && responseArray.Length > 0)
            {
                var firstResponse = responseArray[0];
                
                if (firstResponse.TryGetProperty("success", out var success))
                {
                    if (success.TryGetProperty("username", out var username) && 
                        success.TryGetProperty("clientkey", out var clientKey))
                    {
                        var appKey = username.GetString() ?? "";
                        var clientKeyValue = clientKey.GetString() ?? "";
                        
                        // Update both keys - they MUST match!
                        AppKeyTextBox.Text = appKey;
                        ClientKeyTextBox.Text = clientKeyValue;
                        
                        // Save settings so they persist between sessions
                        // Keys don't expire - you only need to generate them once!
                        var settings = new AppSettings
                        {
                            BridgeIp = BridgeIpTextBox.Text?.Trim() ?? "",
                            AppKey = appKey,
                            ClientKey = clientKeyValue
                        };
                        settings.Save();
                        
                        ConnectionStatus.Text = "Client key generated and saved! Keys don't expire - you can reuse them.";
                        ConnectionStatus.Foreground = Brushes.Green;
                        
                        Console.WriteLine($"[MainWindow] ✓ Generated App Key: {appKey}");
                        Console.WriteLine($"[MainWindow] ✓ Generated Client Key: {clientKeyValue}");
                        Console.WriteLine($"[MainWindow] ✓ Settings saved - keys will be loaded automatically next time!");
                        Console.WriteLine($"[MainWindow] ⚠️ IMPORTANT: These keys are now paired and must be used together!");
                        Console.WriteLine($"[MainWindow] 💡 TIP: Keys don't expire - you only need to generate them once!");
                        
                        // Auto-connect with the new keys
                        await AutoConnectAsync();
                        return;
                    }
                }
                
                if (firstResponse.TryGetProperty("error", out var error))
                {
                    var errorDescription = error.TryGetProperty("description", out var desc) 
                        ? desc.GetString() 
                        : "Unknown error";
                    
                    ConnectionStatus.Text = $"Error: {errorDescription}";
                    ConnectionStatus.Foreground = Brushes.Red;
                    Console.WriteLine($"[MainWindow] ERROR: {errorDescription}");
                    return;
                }
            }

            ConnectionStatus.Text = "Unexpected response from bridge";
            ConnectionStatus.Foreground = Brushes.Red;
        }
        catch (TaskCanceledException)
        {
            ConnectionStatus.Text = "Request timed out. Did you press the link button?";
            ConnectionStatus.Foreground = Brushes.Red;
        }
        catch (Exception ex)
        {
            ConnectionStatus.Text = $"Failed: {ex.Message}";
            ConnectionStatus.Foreground = Brushes.Red;
            Console.WriteLine($"[MainWindow] Exception generating client key: {ex}");
        }
        finally
        {
            GenerateClientKeyButton.IsEnabled = true;
        }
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

            // Save settings when successfully connected (in case IP changed)
            var settings = new AppSettings
            {
                BridgeIp = ip ?? "",
                AppKey = key ?? "",
                ClientKey = ClientKeyTextBox?.Text?.Trim() ?? ""
            };
            settings.Save();

            // Update slider max based on number of lights
            LightPercentageSlider.Maximum = Math.Max(1, lights.Data.Count);
            LightPercentageSlider.Value = Math.Min(LightPercentageSlider.Value, lights.Data.Count);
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
            // Initialize Entertainment API streaming
            var ip = BridgeIpTextBox.Text?.Trim();
            var key = AppKeyTextBox.Text?.Trim();

            Console.WriteLine($"[MainWindow] Initializing Entertainment API...");

            // Get entertainment configurations
            Console.WriteLine($"[MainWindow] Fetching entertainment configurations...");
            var entConfigResponse = await _api.EntertainmentConfiguration.GetAllAsync();
            
            if (entConfigResponse.Data == null || entConfigResponse.Data.Count == 0)
            {
                ConnectionStatus.Text = "No entertainment areas found! Create one in Hue app first.";
                ConnectionStatus.Foreground = Brushes.Red;
                Console.WriteLine($"[MainWindow] ERROR: No entertainment configurations found!");
                Console.WriteLine($"[MainWindow] To fix this:");
                Console.WriteLine($"[MainWindow]   1. Open Philips Hue app");
                Console.WriteLine($"[MainWindow]   2. Go to Settings > Entertainment areas");
                Console.WriteLine($"[MainWindow]   3. Create or select an entertainment area");
                Console.WriteLine($"[MainWindow]   4. Add lights to the entertainment area");
                return;
            }

            Console.WriteLine($"[MainWindow] Found {entConfigResponse.Data.Count} entertainment area(s):");
            foreach (var config in entConfigResponse.Data)
            {
                Console.WriteLine($"[MainWindow]   - '{config.Metadata?.Name}' (ID: {config.Id}, Channels: {config.Channels?.Count ?? 0})");
            }

            // Try to find the entertainment area by ID, or use the first one
            var entConfig = entConfigResponse.Data.FirstOrDefault(e => e.Id.ToString() == EntertainmentAreaId);
            
            if (entConfig == null)
            {
                Console.WriteLine($"[MainWindow] WARNING: Entertainment area '{EntertainmentAreaId}' not found, using first available area");
                entConfig = entConfigResponse.Data.FirstOrDefault();
            }

            if (entConfig == null)
            {
                ConnectionStatus.Text = "Entertainment area not found!";
                ConnectionStatus.Foreground = Brushes.Red;
                Console.WriteLine($"[MainWindow] ERROR: Could not find entertainment area!");
                return;
            }

            Console.WriteLine($"[MainWindow] Using entertainment area: '{entConfig.Metadata?.Name}' (ID: {entConfig.Id})");
            Console.WriteLine($"[MainWindow] Channels: {entConfig.Channels?.Count ?? 0}");

            // Get the client key for Entertainment API
            // CRITICAL: The client key MUST be generated with the SAME app key you're using!
            // If they don't match, you'll get error 80 (DTLS authentication failure)
            var clientKeyTextBox = ClientKeyTextBox?.Text?.Trim();
            string clientKey = !string.IsNullOrWhiteSpace(clientKeyTextBox) ? clientKeyTextBox : "";
            
            if (string.IsNullOrWhiteSpace(clientKey))
            {
                ConnectionStatus.Text = "Client key required! Click 'Generate' to create matching app + client keys.";
                ConnectionStatus.Foreground = Brushes.Red;
                Console.WriteLine($"[MainWindow] ERROR: No client key provided!");
                Console.WriteLine($"[MainWindow] SOLUTION: Click the 'Generate' button to create a new app key AND client key that match.");
                return;
            }
            
            // Validate client key format (should be 32 hex characters)
            if (clientKey.Length != 32 || !System.Text.RegularExpressions.Regex.IsMatch(clientKey, "^[0-9A-Fa-f]{32}$"))
            {
                ConnectionStatus.Text = "Invalid client key format! Should be 32 hex characters.";
                ConnectionStatus.Foreground = Brushes.Red;
                Console.WriteLine($"[MainWindow] ERROR: Client key format invalid! Length: {clientKey.Length}, Format: {clientKey}");
                Console.WriteLine($"[MainWindow] Client key should be 32 hexadecimal characters (like: FAFFB61639DF77573536CF0ACA215A45)");
                return;
            }
            
            // Warn if keys might not match
            Console.WriteLine($"[MainWindow] ⚠️  VERIFY: App Key and Client Key must be generated together!");
            Console.WriteLine($"[MainWindow]    Current App Key: {key?.Substring(0, Math.Min(10, key?.Length ?? 0))}...");
            Console.WriteLine($"[MainWindow]    Current Client Key: {clientKey.Substring(0, Math.Min(10, clientKey.Length))}...");
            Console.WriteLine($"[MainWindow]    If these don't match, you'll get error 80 (DTLS handshake failure)!");
            
            // Create HttpClientHandler that ignores SSL certificate errors (like curl --insecure)
            // Hue bridge uses self-signed certificates
            var httpClientHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
            };
            
            // According to Hue API docs, we need to get the hue-application-id first
            // This is used as the PSK identity for DTLS handshake
            Console.WriteLine($"[MainWindow] Retrieving hue-application-id...");
            string? hueApplicationId = null;
            try
            {
                using var httpClient = new HttpClient(httpClientHandler);
                httpClient.Timeout = TimeSpan.FromSeconds(5);
                httpClient.DefaultRequestHeaders.Clear();
                httpClient.DefaultRequestHeaders.Add("hue-application-key", key ?? "");
                
                var authUrl = $"https://{ip}/auth/v1";
                Console.WriteLine($"[MainWindow] GET {authUrl} with hue-application-key header");
                
                var authResponse = await httpClient.GetAsync(authUrl);
                var authResponseText = await authResponse.Content.ReadAsStringAsync();
                
                Console.WriteLine($"[MainWindow] Auth response status: {authResponse.StatusCode}");
                Console.WriteLine($"[MainWindow] Auth response headers:");
                foreach (var header in authResponse.Headers)
                {
                    Console.WriteLine($"[MainWindow]   {header.Key}: {string.Join(", ", header.Value)}");
                }
                
                if (authResponse.IsSuccessStatusCode && authResponse.Headers.Contains("hue-application-id"))
                {
                    hueApplicationId = authResponse.Headers.GetValues("hue-application-id").FirstOrDefault();
                    Console.WriteLine($"[MainWindow] ✓ Retrieved hue-application-id: {hueApplicationId}");
                }
                else
                {
                    Console.WriteLine($"[MainWindow] ⚠️  WARNING: Could not retrieve hue-application-id!");
                    Console.WriteLine($"[MainWindow]   Status: {authResponse.StatusCode}");
                    Console.WriteLine($"[MainWindow]   Response: {authResponseText}");
                    Console.WriteLine($"[MainWindow]   This might cause DTLS handshake to fail!");
                }
            }
            catch (Exception authEx)
            {
                Console.WriteLine($"[MainWindow] ⚠️  WARNING: Exception retrieving hue-application-id: {authEx.Message}");
                Console.WriteLine($"[MainWindow]   Continuing anyway - StreamingHueClient might handle it...");
            }
            
            Console.WriteLine($"[MainWindow] Creating streaming client with:");
            Console.WriteLine($"[MainWindow]   IP: {ip}");
            Console.WriteLine($"[MainWindow]   App Key: {key?.Substring(0, Math.Min(10, key?.Length ?? 0))}...");
            Console.WriteLine($"[MainWindow]   Client Key: {clientKey.Substring(0, Math.Min(10, clientKey.Length))}...");
            Console.WriteLine($"[MainWindow]   Client Key Length: {clientKey.Length}");
            if (!string.IsNullOrEmpty(hueApplicationId))
            {
                Console.WriteLine($"[MainWindow]   Hue Application ID: {hueApplicationId}");
            }
            
            try
            {
                _streamingClient = new StreamingHueClient(ip ?? "", key ?? "", clientKey);
                Console.WriteLine($"[MainWindow] Streaming client created successfully");
            }
            catch (Exception ex)
            {
                ConnectionStatus.Text = $"Failed to create streaming client: {ex.Message}";
                ConnectionStatus.Foreground = Brushes.Red;
                Console.WriteLine($"[MainWindow] ERROR creating StreamingHueClient: {ex}");
                return;
            }

            // Create StreamingGroup from entertainment channels
            // The new HueApi.Entertainment library accepts the channels directly
            if (entConfig.Channels == null || entConfig.Channels.Count == 0)
            {
                ConnectionStatus.Text = "No channels found in entertainment area!";
                ConnectionStatus.Foreground = Brushes.Red;
                Console.WriteLine($"[MainWindow] ERROR: No channels found in entertainment configuration!");
                Console.WriteLine($"[MainWindow] Make sure your entertainment area has lights assigned in the Hue app.");
                return;
            }

            Console.WriteLine($"[MainWindow] Found {entConfig.Channels.Count} channels in entertainment area:");
            foreach (var channel in entConfig.Channels)
            {
                Console.WriteLine($"[MainWindow]   Channel {channel.ChannelId}: Position=({channel.Position?.X:F2}, {channel.Position?.Y:F2}, {channel.Position?.Z:F2})");
                if (channel.Members != null)
                {
                    foreach (var member in channel.Members)
                    {
                        Console.WriteLine($"[MainWindow]     Member: Service={member.Service?.Rid}, Type={member.Service?.Rtype}");
                    }
                }
            }

            Console.WriteLine($"[MainWindow] Creating streaming group with {entConfig.Channels.Count} channels...");
            _streamingGroup = new StreamingGroup(entConfig.Channels.ToList());

            // Find lights NOT in entertainment area (e.g., IKEA lamp) for REST API updates
            try
            {
                var allLightsResponse = await _api.Light.GetAllAsync();
                var allLights = allLightsResponse.Data ?? new List<HueApi.Models.Light>();
                
                // Get light IDs that ARE in the entertainment area
                var entertainmentLightIds = new HashSet<Guid>();
                foreach (var channel in entConfig.Channels)
                {
                    if (channel.Members != null)
                    {
                        foreach (var member in channel.Members)
                        {
                            if (member.Service?.Rid != null)
                            {
                                entertainmentLightIds.Add(member.Service.Rid);
                            }
                        }
                    }
                }
                
                // Find lights NOT in entertainment area - filter to IKEA only and take just 1
                _nonEntertainmentLightIds = allLights
                    .Where(l => !entertainmentLightIds.Contains(l.Id))
                    .Where(l => l.Metadata?.Name?.Contains("IKEA", StringComparison.OrdinalIgnoreCase) ?? false)
                    .Select(l => l.Id)
                    .Take(1)  // Only use one IKEA lamp
                    .ToList();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MainWindow] Warning: Could not find non-entertainment lights: {ex.Message}");
            }

            // Start the entertainment area via REST API before connecting
            // User confirmed this works: curl -X PUT https://192.168.10.143/clip/v2/resource/entertainment_configuration/<id> --insecure
            Console.WriteLine($"[MainWindow] Starting entertainment area via REST API...");
            try
            {
                // Start the entertainment area by sending a PUT request
                // Use the same HttpClientHandler that ignores SSL cert errors
                using var httpClient = new HttpClient(httpClientHandler);
                httpClient.Timeout = TimeSpan.FromSeconds(5);
                
                var areaId = entConfig.Id.ToString();
                // User confirmed this endpoint format works:
                var startUrl = $"https://{ip}/clip/v2/resource/entertainment_configuration/{areaId}";
                
                // Add authentication header
                httpClient.DefaultRequestHeaders.Clear();
                httpClient.DefaultRequestHeaders.Add("hue-application-key", key ?? "");
                
                var startBody = new
                {
                    action = "start"
                };
                
                var startJson = JsonSerializer.Serialize(startBody);
                var startContent = new StringContent(startJson, Encoding.UTF8, "application/json");
                
                Console.WriteLine($"[MainWindow] Sending start request to: {startUrl}");
                var startResponse = await httpClient.PutAsync(startUrl, startContent);
                var startResponseText = await startResponse.Content.ReadAsStringAsync();
                
                Console.WriteLine($"[MainWindow] Start response status: {startResponse.StatusCode}");
                Console.WriteLine($"[MainWindow] Start response: {startResponseText}");
                
                if (!startResponse.IsSuccessStatusCode)
                {
                    Console.WriteLine($"[MainWindow] ⚠️  WARNING: Failed to start entertainment area via REST API");
                    Console.WriteLine($"[MainWindow] Status: {startResponse.StatusCode}, Response: {startResponseText}");
                    Console.WriteLine($"[MainWindow] Trying alternative endpoint format (without /resource)...");
                    
                    // Try alternative endpoint format (without /resource) as per docs
                    var altUrl = $"https://{ip}/clip/v2/entertainment_configuration/{areaId}";
                    Console.WriteLine($"[MainWindow] PUT {altUrl}");
                    var altResponse = await httpClient.PutAsync(altUrl, startContent);
                    var altResponseText = await altResponse.Content.ReadAsStringAsync();
                    Console.WriteLine($"[MainWindow] Alt response status: {altResponse.StatusCode}");
                    Console.WriteLine($"[MainWindow] Alt response: {altResponseText}");
                    
                    if (!altResponse.IsSuccessStatusCode)
                    {
                        Console.WriteLine($"[MainWindow] ⚠️  Both endpoint formats failed. Continuing anyway...");
                    }
                    else
                    {
                        Console.WriteLine($"[MainWindow] ✓ Entertainment area started via REST API (alternative endpoint)");
                    }
                }
                else
                {
                    Console.WriteLine($"[MainWindow] ✓ Entertainment area started via REST API");
                }
                
                // Wait a moment for the status to update to "active"
                Console.WriteLine($"[MainWindow] Waiting 1 second for entertainment area status to update...");
                await Task.Delay(1000);
            }
            catch (Exception startEx)
            {
                Console.WriteLine($"[MainWindow] WARNING: Exception starting entertainment area: {startEx.Message}");
                Console.WriteLine($"[MainWindow] Continuing with connection attempt...");
            }

            // Connect to entertainment area
            Console.WriteLine($"[MainWindow] ========================================");
            Console.WriteLine($"[MainWindow] CONNECTION ATTEMPT");
            Console.WriteLine($"[MainWindow] ========================================");
            Console.WriteLine($"[MainWindow] Entertainment Area Details:");
            Console.WriteLine($"[MainWindow]   Area ID: {entConfig.Id}");
            Console.WriteLine($"[MainWindow]   Area ID (string): {entConfig.Id.ToString()}");
            Console.WriteLine($"[MainWindow]   Area ID (GUID): {entConfig.Id}");
            Console.WriteLine($"[MainWindow]   Area Name: {entConfig.Metadata?.Name}");
            Console.WriteLine($"[MainWindow]   Area Status: {entConfig.Status}");
            Console.WriteLine($"[MainWindow]   Number of channels: {entConfig.Channels.Count}");
            Console.WriteLine($"[MainWindow] ");
            Console.WriteLine($"[MainWindow] Streaming Client Details:");
            Console.WriteLine($"[MainWindow]   Bridge IP: {ip}");
            Console.WriteLine($"[MainWindow]   App Key: {key}");
            Console.WriteLine($"[MainWindow]   Client Key: {clientKey}");
            Console.WriteLine($"[MainWindow] ========================================");

            // Entertainment area was already started above via REST API, so we're ready to connect
            Console.WriteLine($"[MainWindow] Entertainment area should now be active after REST API start command");
            
            // Connect to the entertainment area using ConnectAsync with Guid
            try
            {
                Console.WriteLine($"[MainWindow] Attempting DTLS connection with area ID: '{entConfig.Id}'");
                Console.WriteLine($"[MainWindow] This will perform DTLS handshake with the bridge...");
                
                await _streamingClient.ConnectAsync(entConfig.Id);
                Console.WriteLine($"[MainWindow] ✓✓✓ SUCCESS! Connected to entertainment area via DTLS!");
            }
            catch (Exception connectEx)
            {
                var errorMsg = connectEx.Message;
                Console.WriteLine($"[MainWindow] ERROR: Failed to connect to entertainment area!");
                Console.WriteLine($"[MainWindow]   Exception type: {connectEx.GetType().Name}");
                Console.WriteLine($"[MainWindow]   Exception message: {errorMsg}");
                Console.WriteLine($"[MainWindow]   Full exception: {connectEx}");
                
                // Check if it's an error 80 (authentication issue)
                if (errorMsg.Contains("80") || errorMsg.Contains("internal_error") || errorMsg.Contains("internal error"))
                {
                    ConnectionStatus.Text = "Auth failed (error 80). Ensure client key matches app key used during generation.";
                    ConnectionStatus.Foreground = Brushes.Red;
                    Console.WriteLine($"[MainWindow] ========================================");
                    Console.WriteLine($"[MainWindow] ERROR 80 - Authentication Failed");
                    Console.WriteLine($"[MainWindow] ========================================");
                    Console.WriteLine($"[MainWindow] This error means the client key doesn't match the app key.");
                    Console.WriteLine($"[MainWindow] ");
                    Console.WriteLine($"[MainWindow] Current App Key: {key}");
                    Console.WriteLine($"[MainWindow] Current Client Key: {clientKey}");
                    Console.WriteLine($"[MainWindow] ");
                    Console.WriteLine($"[MainWindow] SOLUTION:");
                    Console.WriteLine($"[MainWindow]   1. Press the link button on your Hue Bridge");
                    Console.WriteLine($"[MainWindow]   2. Click 'Generate' button in the app");
                    Console.WriteLine($"[MainWindow]   3. This will create a NEW app key AND client key that match");
                    Console.WriteLine($"[MainWindow]   4. OR: Make sure the client key was generated with THIS app key");
                    Console.WriteLine($"[MainWindow] ========================================");
                }
                else
                {
                    ConnectionStatus.Text = $"Connection failed: {errorMsg}";
                    ConnectionStatus.Foreground = Brushes.Red;
                }
                throw; // Re-throw to be caught by outer catch
            }

            // Get the base layer from the streaming group
            var baseLayer = _streamingGroup.GetNewLayer(isBaseLayer: true);
            Console.WriteLine($"[MainWindow] Created base layer with {baseLayer.Count()} lights");
            
            // Verify lights are accessible
            if (baseLayer.Count() == 0)
            {
                ConnectionStatus.Text = "No lights in base layer! Check entertainment area configuration.";
                ConnectionStatus.Foreground = Brushes.Red;
                Console.WriteLine($"[MainWindow] ERROR: Base layer has 0 lights!");
                return;
            }
            
            Console.WriteLine($"[MainWindow] Base layer lights:");
            foreach (var light in baseLayer)
            {
                Console.WriteLine($"[MainWindow]   Light ID: {light.Id}, State: {light.State}");
                // Try to get more info about the light
                var lightType = light.GetType();
                var lightProps = lightType.GetProperties();
                foreach (var prop in lightProps)
                {
                    try
                    {
                        var value = prop.GetValue(light);
                        if (value != null && !string.IsNullOrEmpty(value.ToString()) && value.ToString().Length < 100)
                        {
                            Console.WriteLine($"[MainWindow]     {prop.Name} = {value}");
                        }
                    }
                    catch { }
                }
            }

            // Start auto-update at 50Hz (recommended by Hue docs)
            // AutoUpdateAsync continuously sends light states to the bridge via UDP
            _cts = new CancellationTokenSource();
            _ = _streamingClient.AutoUpdateAsync(_streamingGroup, _cts.Token, 50);
            Console.WriteLine($"[MainWindow] Auto-update started at 50Hz");

            // Get palette colors
            var palette = ColorPalette.Select(c => c.HexValue).ToList();
            var lightsToChange = (int)LightPercentageSlider.Value;

            // Setup beat sync with Entertainment controller
            _beatQueue = Channel.CreateUnbounded<BeatInfo>();
            _beatController = new EntertainmentBeatController(_streamingGroup, baseLayer, palette, lightsToChange);

            // Set up palette cycling with all presets
            var allPalettes = _presetPalettes.Select(p => p.Colors.ToList()).ToList();
            _beatController.SetPalettes(allPalettes);

            // Load settings for palette switching timing
            var settings = AppSettings.Load();
            _beatController.ConfigurePaletteSwitching(settings.PaletteSwitchIntervalSeconds, settings.PaletteSwitchVarianceSeconds);

            // Subscribe to palette switch events to update UI
            _beatController.OnPaletteSwitched += OnPaletteSwitchedInController;

            Console.WriteLine($"[MainWindow] Entertainment beat controller initialized with {_presetPalettes.Count} cycling palettes");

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
        
        // Stop Entertainment streaming first
        _cts?.Cancel();
        _streamingClient?.Close();
        _streamingClient = null;
        _streamingGroup = null;
        
        _beatController?.Dispose();
        _beatController = null;

        // Stop timer-based beats if active
        _bpmTimerCts?.Cancel();
        _bpmTimerCts = null;

        StartButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        BpmDisplay.Text = "--";
        BpmDisplay.Foreground = Brushes.White;
        ConnectionStatus.Text = "Stopped";
        ConnectionStatus.Foreground = Brushes.Gray;

        Console.WriteLine("[MainWindow] Entertainment streaming stopped");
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

    private void OnLightSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // Update the beat controller with the new number of lights to flash
        if (_beatController != null)
        {
            int lightsToFlash = (int)e.NewValue;
            _beatController.UpdateLightsToFlash(lightsToFlash);
        }
    }

    private void OnBrightnessSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // Update the beat controller with the new brightness values
        if (_beatController != null)
        {
            double minBrightness = MinBrightnessSlider.Value;
            double maxBrightness = MaxBrightnessSlider.Value;
            _beatController.UpdateBrightness(minBrightness, maxBrightness);
        }
    }

    private void OnLockBpmClick(object? sender, RoutedEventArgs e)
    {
        if (_lockedBpm.HasValue)
        {
            // Unlock - go back to audio detection
            _lockedBpm = null;
            LockBpmButton.Content = "🔓 Lock";
            BpmStatusLabel.Text = "Using audio detection";
            BpmStatusLabel.Foreground = Brushes.Gray;
            
            // Stop timer-based beats
            _bpmTimerCts?.Cancel();
            _bpmTimerCts = null;
            
            Console.WriteLine("[BPM] Unlocked - returning to audio detection");
            
            // Restart audio listener if sync is running
            if (_beatController != null && _cts != null && !_cts.Token.IsCancellationRequested)
            {
                _ = RestartAudioMidiListening();
            }
        }
        else
        {
            // Lock - parse BPM from input
            if (double.TryParse(BpmInputBox.Text, out double bpm) && bpm >= 60 && bpm <= 200)
            {
                _lockedBpm = bpm;
                LockBpmButton.Content = "🔒 Unlock";
                BpmStatusLabel.Text = $"Locked at {bpm:F0} BPM";
                BpmStatusLabel.Foreground = Brushes.LimeGreen;
                
                Console.WriteLine($"[BPM] Locked at {bpm:F0} BPM");
                
                // Switch to timer-based beats if sync is running
                if (_beatController != null)
                {
                    SwitchToTimerBasedBeats();
                }
            }
            else
            {
                BpmStatusLabel.Text = "Enter 60-200 BPM";
                BpmStatusLabel.Foreground = Brushes.Orange;
            }
        }
    }

    private void UpdateDetectedBpm(double bpm)
    {
        Dispatcher.UIThread.Post(() =>
        {
            DetectedBpmLabel.Text = $"Detected: {bpm:F0}";
            
            // Also update input box if not locked
            if (!_lockedBpm.HasValue)
            {
                BpmInputBox.Text = $"{bpm:F0}";
            }
        });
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

    private async Task PumpBeatsAsync(ChannelReader<BeatInfo> reader, EntertainmentBeatController controller, CancellationToken token)
    {
        try
        {
            while (await reader.WaitToReadAsync(token))
            {
                while (reader.TryRead(out var beat))
                {
                    // If BPM is locked, skip audio beats (timer is handling it)
                    if (_lockedBpm.HasValue)
                    {
                        // Just drain the channel, don't process beats
                        continue;
                    }

                    await controller.OnBeatAsync(beat, token);
                    
                    // Update non-entertainment lights (IKEA) sporadically via REST API
                    await UpdateNonEntertainmentLightsAsync();

                    // Update BPM display on UI thread
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        BpmDisplay.Text = $"{beat.Bpm:F1}";
                        BpmDisplay.Foreground = Brushes.White;
                        
                        // Update detected BPM label and input box (if not locked)
                        DetectedBpmLabel.Text = $"Detected: {beat.Bpm:F0}";
                        if (!_lockedBpm.HasValue)
                        {
                            BpmInputBox.Text = $"{beat.Bpm:F0}";
                        }
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation
        }
    }

    /// <summary>
    /// Update non-entertainment lights (like IKEA lamp) via REST API
    /// Called sporadically every N beats to change color
    /// </summary>
    private async Task UpdateNonEntertainmentLightsAsync()
    {
        if (_api == null || _nonEntertainmentLightIds.Count == 0)
            return;
            
        _ikeaBeatCounter++;
        
        // Only update every N beats
        if (_ikeaBeatCounter % IKEA_UPDATE_INTERVAL != 0)
            return;
            
        try
        {
            // Pick a random color from the palette
            var palette = ColorPalette.Select(c => c.HexValue).ToList();
            if (palette.Count == 0)
                return;
                
            var colorHex = palette[_ikeaRandom.Next(palette.Count)];
            var color = new HueApi.ColorConverters.RGBColor(colorHex);
            
            // Convert RGB to XY for Hue API (RGBColor uses 0-1 doubles, RgbToXy needs 0-255 bytes)
            byte r = (byte)(color.R * 255);
            byte g = (byte)(color.G * 255);
            byte b = (byte)(color.B * 255);
            var (x, y) = RgbToXy(r, g, b);
            var update = new UpdateLight().TurnOn().SetColor(x, y);
            
            // Update each non-entertainment light
            foreach (var lightId in _nonEntertainmentLightIds)
            {
                // Fire and forget - don't wait for response to avoid blocking beats
                _ = _api.Light.UpdateAsync(lightId, update);
            }
        }
        catch
        {
            // Silently ignore errors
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

    // Tap Tempo functionality
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // Check if Shift key is pressed
        if (e.Key == Key.LeftShift || e.Key == Key.RightShift)
        {
            if (!_isTapping)
            {
                // Start tapping session
                _isTapping = true;
                _tapTimestamps.Clear();
                TapTempoStatus.Text = "Tapping... (0 taps)";
                TapTempoStatus.Foreground = Brushes.Cyan;
                Console.WriteLine("[TapTempo] Started tap session");
            }

            // Record tap
            var currentTime = _tapStopwatch.Elapsed.TotalSeconds;
            _tapTimestamps.Add(currentTime);

            // Update UI
            TapTempoStatus.Text = $"Tapping... ({_tapTimestamps.Count} taps)";

            // Calculate BPM if we have at least 2 taps
            if (_tapTimestamps.Count >= 2)
            {
                CalculateAndLockBpm();
            }

            // Auto-finalize after 5 seconds of taps or 10 taps
            if (_tapTimestamps.Count >= 10)
            {
                FinalizeTapTempo();
            }
        }
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        // Check if Shift key is released
        if (e.Key == Key.LeftShift || e.Key == Key.RightShift)
        {
            if (_isTapping && _tapTimestamps.Count > 0)
            {
                // Check if enough time has passed (1 second) or we have enough taps
                var lastTapTime = _tapTimestamps.Last();
                var timeSinceLastTap = _tapStopwatch.Elapsed.TotalSeconds - lastTapTime;

                if (timeSinceLastTap > 1.0 || _tapTimestamps.Count >= 4)
                {
                    FinalizeTapTempo();
                }
            }
        }
    }

    private void CalculateAndLockBpm()
    {
        if (_tapTimestamps.Count < 2)
            return;

        // Calculate intervals between taps
        var intervals = new List<double>();
        for (int i = 1; i < _tapTimestamps.Count; i++)
        {
            intervals.Add(_tapTimestamps[i] - _tapTimestamps[i - 1]);
        }

        // Average interval in seconds
        var avgInterval = intervals.Average();

        // Convert to BPM (60 seconds / interval)
        _lockedBpm = 60.0 / avgInterval;

        Console.WriteLine($"[TapTempo] Calculated BPM: {_lockedBpm:F1} from {_tapTimestamps.Count} taps");
    }

    private void FinalizeTapTempo()
    {
        if (_tapTimestamps.Count < 2)
        {
            TapTempoStatus.Text = "Need at least 2 taps!";
            TapTempoStatus.Foreground = Brushes.Red;
            _isTapping = false;
            _tapTimestamps.Clear();
            return;
        }

        CalculateAndLockBpm();
        _isTapping = false;

        // Show locked status
        TapTempoStatus.Text = $"🔒 Locked at {_lockedBpm:F1} BPM";
        TapTempoStatus.Foreground = Brushes.LimeGreen;
        UnlockBpmButton.IsVisible = true;

        Console.WriteLine($"[TapTempo] BPM locked to {_lockedBpm:F1}");

        // Switch to timer-based beat generation
        SwitchToTimerBasedBeats();
    }

    private void SwitchToTimerBasedBeats()
    {
        if (!_lockedBpm.HasValue || _beatController == null)
            return;

        // Stop audio/MIDI listening
        Console.WriteLine($"[TapTempo] Stopping audio/MIDI listener and switching to timer-based beats at {_lockedBpm:F1} BPM");

        _midiListener?.Dispose();
        _midiListener = null;
        _audioListener?.Dispose();
        _audioListener = null;

        // Start timer-based beat generation
        _bpmTimerCts = new CancellationTokenSource();
        _beatIndex = 0;

        _ = Task.Run(async () =>
        {
            var bpm = _lockedBpm.Value;
            var intervalMs = (int)(60000.0 / bpm); // milliseconds per beat

            Console.WriteLine($"[TapTempo] Timer started: {intervalMs}ms per beat ({bpm:F1} BPM)");

            try
            {
                while (!_bpmTimerCts.Token.IsCancellationRequested)
                {
                    var beat = new BeatInfo(bpm, _beatIndex++);

                    if (_beatController != null && _cts != null && !_cts.Token.IsCancellationRequested)
                    {
                        await _beatController.OnBeatAsync(beat, _cts.Token);
                        
                        // Update non-entertainment lights (IKEA) sporadically via REST API
                        await UpdateNonEntertainmentLightsAsync();

                        // Update UI
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            BpmDisplay.Text = $"{bpm:F1}";
                            BpmDisplay.Foreground = Brushes.LimeGreen;
                        });
                    }

                    await Task.Delay(intervalMs, _bpmTimerCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine($"[TapTempo] Timer-based beats stopped");
            }
        }, _bpmTimerCts.Token);
    }

    private async void OnUnlockBpmClick(object? sender, RoutedEventArgs e)
    {
        _lockedBpm = null;
        UnlockBpmButton.IsVisible = false;
        TapTempoStatus.Text = "Hold Shift to tap tempo";
        TapTempoStatus.Foreground = Brushes.Gray;
        _tapTimestamps.Clear();

        // Stop timer-based beats
        _bpmTimerCts?.Cancel();
        _bpmTimerCts = null;

        Console.WriteLine("[TapTempo] BPM unlocked - returning to audio/MIDI detection");

        // Restart audio/MIDI listening if sync is running
        if (_beatController != null && _cts != null && !_cts.Token.IsCancellationRequested)
        {
            await RestartAudioMidiListening();
        }

        // Reset BPM display color
        BpmDisplay.Foreground = Brushes.White;
    }

    private async Task RestartAudioMidiListening()
    {
        if (_beatQueue == null)
            return;

        var selectedMode = InputModeComboBox.SelectedItem as ComboBoxItem;
        var mode = selectedMode?.Content?.ToString();

        Console.WriteLine($"[TapTempo] Restarting {mode} listener");

        if (mode == "MIDI Clock")
        {
            var selectedDeviceName = MidiDeviceComboBox.SelectedItem as string;
            if (!string.IsNullOrEmpty(selectedDeviceName) && selectedDeviceName != "No MIDI devices found")
            {
                _midiListener = new MidiClockListener(selectedDeviceName, _beatQueue);
            }
        }
        else if (mode == "Audio Input")
        {
            var selectedDevice = AudioDeviceComboBox.SelectedItem as string;

            if (!string.IsNullOrEmpty(selectedDevice) && !selectedDevice.Contains("Error") && selectedDevice != "No audio devices found")
            {
                // Parse device index from "X: Device Name"
                var parts = selectedDevice.Split(':');
                if (parts.Length > 0 && int.TryParse(parts[0], out int deviceIndex))
                {
                    _audioListener = new AudioBeatListener(deviceIndex, _beatQueue);
                }
            }
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// Called when the beat controller switches to a new palette
    /// </summary>
    private void OnPaletteSwitchedInController(int paletteIndex)
    {
        _currentPresetIndex = paletteIndex;
        var preset = _presetPalettes[paletteIndex];

        Console.WriteLine($"[MainWindow] Palette switched to: {preset.Name}");

        // Update UI on the UI thread
        Dispatcher.UIThread.Post(() =>
        {
            // Update the color palette display
            ColorPalette.Clear();
            foreach (var color in preset.Colors)
            {
                ColorPalette.Add(new ColorItem(color));
            }

            // Update the palette label
            CurrentPaletteLabel.Text = $"🎨 Now playing: {preset.Name}";
            CurrentPaletteLabel.Foreground = Brushes.Cyan;
        });
    }

}

// Helper class for preset palettes
public class PresetPalette
{
    public string Name { get; }
    public string[] Colors { get; }

    public PresetPalette(string name, string[] colors)
    {
        Name = name;
        Colors = colors;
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
