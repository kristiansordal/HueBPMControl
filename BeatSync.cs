using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using HueApi;
using HueApi.ColorConverters;
using HueApi.Models.Requests;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;

namespace HueHapi;

public record SimpleLight(string Id, string Name);
public record BeatInfo(double Bpm, int BeatIndex);

public sealed class MidiClockListener : IDisposable
{
    private readonly IInputDevice _inputDevice;
    private const int TicksPerBeat = 24;
    private int _tickCount;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private double _lastBeatTime = -1;
    private readonly Channel<BeatInfo> _channel;
    private double _bpm = 120;
    private int _beatIndex;

    public MidiClockListener(string deviceName, Channel<BeatInfo> channel)
    {
        _channel = channel;
        _inputDevice = InputDevice.GetByName(deviceName);
        _inputDevice.EventReceived += OnEventReceived;
        _inputDevice.StartEventsListening();
    }

    private async void OnEventReceived(object? sender, MidiEventReceivedEventArgs e)
    {
        // MIDI clock tick message (TimingClock)
        if (e.Event is not TimingClockEvent)
            return;

        var now = _stopwatch.Elapsed.TotalSeconds;
        _tickCount++;

        if (_tickCount % TicksPerBeat == 0)
        {
            if (_lastBeatTime >= 0)
            {
                var delta = now - _lastBeatTime;
                if (delta > 0)
                {
                    var instantBpm = 60.0 / delta;
                    // light smoothing to avoid jumpiness
                    _bpm = (_bpm * 0.7) + (instantBpm * 0.3);
                }
            }
            _lastBeatTime = now;
            var beat = new BeatInfo(_bpm, _beatIndex++);
            await _channel.Writer.WriteAsync(beat);
        }
    }

    public void Dispose()
    {
        _inputDevice.EventReceived -= OnEventReceived;
        _inputDevice.StopEventsListening();
        _inputDevice.Dispose();
    }
}

public sealed class AudioBeatListener : IDisposable
{
    private readonly Channel<BeatInfo> _channel;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private double _lastBeatTime = -1;
    private double _bpm = 128;  // Start with typical house/techno BPM
    private int _beatIndex;
    private readonly Queue<double> _bassEnergyHistory = new();
    private readonly Queue<double> _beatIntervals = new();  // Track beat intervals for BPM
    private readonly object _lock = new();
    private const int SampleRate = 44100;
    private const double BeatThreshold = 1.4;  // Sensitivity for beat detection
    private const int HistorySize = 30;  // ~0.7 seconds of history
    private const double MinBeatInterval = 0.2;  // Min 200ms between beats (300 BPM max)
    private const double MaxBeatInterval = 1.5;  // Max 1.5s between beats (40 BPM min)
    private const int BpmHistorySize = 8;  // Number of intervals to average for BPM
    private System.Diagnostics.Process? _ffmpegProcess;
    private bool _disposed = false;

    // Low-pass filter state for bass isolation
    private double _lpfState1 = 0;
    private double _lpfState2 = 0;
    private const double LpfCutoff = 150.0;  // Hz - focus on kick drum frequencies

    // Advanced BPM detection using autocorrelation
    private readonly Queue<double> _energyHistoryForBpm = new();
    private const int BpmAnalysisWindowSamples = 88200; // 2 seconds at 44.1kHz
    private readonly List<double> _bpmCandidates = new();
    private double _confirmedBpm = 128;
    private int _bpmConfidenceCounter = 0;
    private const int BpmConfidenceThreshold = 10; // Number of consistent readings needed

    // Phase tracking for beat prediction
    private double _beatPhase = 0;  // Current position in beat cycle (0-1)
    private double _lastBeatPredictionError = 0;
    private const double PhaseCorrection = 0.15; // How much to adjust phase based on errors

    public AudioBeatListener(int deviceIndex, Channel<BeatInfo> channel)
    {
        _channel = channel;
        
        try
        {
            // Use ffmpeg for audio capture on macOS (most reliable cross-platform solution)
            // ffmpeg can capture from CoreAudio devices
            StartFfmpegCapture(deviceIndex);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to initialize audio capture: {ex.Message}. Make sure ffmpeg is installed (brew install ffmpeg)", ex);
        }
    }

    private void StartFfmpegCapture(int deviceIndex)
    {
        Console.WriteLine($"[AudioBeatListener] ================================================");
        Console.WriteLine($"[AudioBeatListener] Starting audio capture...");

        // Get available audio devices using ffmpeg
        var deviceListProcess = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = "-f avfoundation -list_devices true -i \"\" 2>&1",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        deviceListProcess.Start();
        var output = deviceListProcess.StandardError.ReadToEnd();
        deviceListProcess.WaitForExit();

        // Parse device list and find input devices
        var lines = output.Split('\n');
        var inputDevices = new List<(int index, string name)>();
        bool inInputSection = false;

        Console.WriteLine($"[AudioBeatListener] Available audio input devices:");

        foreach (var line in lines)
        {
            if (line.Contains("AVFoundation audio devices"))
                inInputSection = true;
            else if (line.Contains("AVFoundation video devices"))
                inInputSection = false;
            else if (inInputSection && line.Contains("]"))
            {
                var match = System.Text.RegularExpressions.Regex.Match(line, @"\[(\d+)\] (.+)");
                if (match.Success)
                {
                    var idx = int.Parse(match.Groups[1].Value);
                    var name = match.Groups[2].Value.Trim();
                    inputDevices.Add((idx, name));

                    // Show helpful hints for each device
                    var hint = "";
                    if (name.Contains("BlackHole 2ch") && !name.Contains("Aggregate"))
                        hint = " ← RECOMMENDED for this app";
                    else if (name.Contains("Aggregate") || name.Contains("+"))
                        hint = " ← DON'T use this (use for Rekordbox OUTPUT only)";
                    else if (name.Contains("MacBook") && name.Contains("Microphone"))
                        hint = " ← Physical microphone (will work but picks up room audio)";

                    Console.WriteLine($"[AudioBeatListener]   [{idx}] {name}{hint}");
                }
            }
        }

        if (deviceIndex < 0 || deviceIndex >= inputDevices.Count)
        {
            throw new ArgumentException($"Invalid audio device index: {deviceIndex}. Available devices: {inputDevices.Count}");
        }

        var selectedDevice = inputDevices[deviceIndex];
        Console.WriteLine($"[AudioBeatListener] ------------------------------------------------");
        Console.WriteLine($"[AudioBeatListener] Selected device: [{selectedDevice.index}] {selectedDevice.name}");
        
        // Check if it's the aggregate device (shouldn't be used for capture)
        if (selectedDevice.name.Contains("Aggregate", StringComparison.OrdinalIgnoreCase) ||
            selectedDevice.name.Contains("+", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[AudioBeatListener] WARNING: You selected an aggregate device ({selectedDevice.name})!");
            Console.WriteLine($"[AudioBeatListener] Aggregate devices don't work for audio capture in AVFoundation.");
            Console.WriteLine($"[AudioBeatListener] You need to select the individual 'BlackHole 2ch' device instead.");
            Console.WriteLine($"[AudioBeatListener] ");
            Console.WriteLine($"[AudioBeatListener] NOTE: Aggregate devices are for INPUT (recording multiple sources).");
            Console.WriteLine($"[AudioBeatListener] For Rekordbox OUTPUT, you need a 'Multi-Output Device' instead!");
            Console.WriteLine($"[AudioBeatListener] Create one in Audio MIDI Setup with BlackHole + DDJ-400.");
        }

        // Check if it's BlackHole
        if (selectedDevice.name.Contains("BlackHole", StringComparison.OrdinalIgnoreCase) &&
            !selectedDevice.name.Contains("Aggregate", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[AudioBeatListener] ✓ Perfect! BlackHole 2ch device detected");
            Console.WriteLine($"[AudioBeatListener] ");
            Console.WriteLine($"[AudioBeatListener] COMPLETE SETUP GUIDE:");
            Console.WriteLine($"[AudioBeatListener] ================================================");
            Console.WriteLine($"[AudioBeatListener] 1. Open 'Audio MIDI Setup' app");
            Console.WriteLine($"[AudioBeatListener] 2. Click '+' button → Create 'Multi-Output Device' (NOT Aggregate!)");
            Console.WriteLine($"[AudioBeatListener] 3. In the Multi-Output Device, check BOTH:");
            Console.WriteLine($"[AudioBeatListener]    ✓ BlackHole 2ch");
            Console.WriteLine($"[AudioBeatListener]    ✓ DDJ-400 (or your speakers)");
            Console.WriteLine($"[AudioBeatListener] 4. In Rekordbox: Set audio OUTPUT to 'Multi-Output Device'");
            Console.WriteLine($"[AudioBeatListener] 5. In this app: Keep 'BlackHole 2ch' selected (you already did this!)");
            Console.WriteLine($"[AudioBeatListener] ");
            Console.WriteLine($"[AudioBeatListener] Result: Audio goes to speakers AND this app captures beats!");
            Console.WriteLine($"[AudioBeatListener] ================================================");
        }
        
        // Start ffmpeg to capture audio and output raw PCM
        // Note: The format is ":deviceIndex" where deviceIndex is the audio device number
        var ffmpegArgs = $"-f avfoundation -i \":{selectedDevice.index}\" -ar {SampleRate} -ac 1 -f s16le -";
        
        _ffmpegProcess = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = ffmpegArgs,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        _ffmpegProcess.ErrorDataReceived += (s, e) => 
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                // Only log errors and warnings
                var data = e.Data;
                if (data.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                    data.Contains("warning", StringComparison.OrdinalIgnoreCase) ||
                    data.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                    data.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
                    data.Contains("denied", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"[FFmpeg] {data}");
                }
            }
        };
        
        _ffmpegProcess.Start();
        Console.WriteLine($"[AudioBeatListener] FFmpeg started (PID: {_ffmpegProcess.Id})");
        Console.WriteLine($"[AudioBeatListener] ================================================");
        Console.WriteLine($"[AudioBeatListener] ");
        Console.WriteLine($"[AudioBeatListener] TROUBLESHOOTING IF NO AUDIO:");
        Console.WriteLine($"[AudioBeatListener]   1. Make sure Rekordbox is PLAYING music");
        Console.WriteLine($"[AudioBeatListener]   2. In Rekordbox preferences, set audio OUTPUT to your aggregate device");
        Console.WriteLine($"[AudioBeatListener]   3. Your aggregate device should include BlackHole 2ch as a SUB-DEVICE");
        Console.WriteLine($"[AudioBeatListener]   4. Check System Settings > Sound to see if BlackHole shows signal");
        Console.WriteLine($"[AudioBeatListener]   5. You might need to grant Microphone permission to this app");
        Console.WriteLine($"[AudioBeatListener] ");
        Console.WriteLine($"[AudioBeatListener] Waiting for audio data...");
        Console.WriteLine($"[AudioBeatListener] ================================================");
        _ffmpegProcess.BeginErrorReadLine();

        // Start reading audio data in background
        _ = Task.Run(ReadAudioData);
    }

    private async Task ReadAudioData()
    {
        const int bufferSize = 4096; // 16-bit samples = 2 bytes per sample
        byte[] buffer = new byte[bufferSize];
        int zeroByteReads = 0;
        int totalBuffers = 0;
        int nonZeroBuffers = 0;
        double maxSignalStrength = 0;
        int silentBuffers = 0;

        Console.WriteLine("[AudioBeatListener] Starting to read audio data...");

        while (!_disposed && _ffmpegProcess != null && !_ffmpegProcess.HasExited)
        {
            try
            {
                int bytesRead = await _ffmpegProcess.StandardOutput.BaseStream.ReadAsync(buffer, 0, bufferSize);
                totalBuffers++;

                if (bytesRead > 0)
                {
                    // Calculate signal strength
                    double signalStrength = 0;
                    int sampleCount = bytesRead / 2;
                    for (int i = 0; i < sampleCount; i++)
                    {
                        short sample = BitConverter.ToInt16(buffer, i * 2);
                        double normalized = Math.Abs(sample / 32768.0);
                        signalStrength = Math.Max(signalStrength, normalized);
                    }

                    maxSignalStrength = Math.Max(maxSignalStrength, signalStrength);

                    bool hasSignal = signalStrength > 0.001;
                    if (hasSignal)
                    {
                        nonZeroBuffers++;
                        silentBuffers = 0;
                    }
                    else
                    {
                        silentBuffers++;
                    }

                    // Progress updates
                    if (totalBuffers == 10)
                    {
                        if (nonZeroBuffers > 0)
                        {
                            Console.WriteLine($"[AudioBeatListener] ✓ Audio signal detected! Max strength: {maxSignalStrength:F3}");
                        }
                        else
                        {
                            Console.WriteLine($"[AudioBeatListener] ⚠ No audio signal detected yet. Is Rekordbox playing?");
                        }
                    }
                    else if (totalBuffers == 100)
                    {
                        Console.WriteLine($"[AudioBeatListener] Stats: {nonZeroBuffers}/100 buffers had signal (max: {maxSignalStrength:F3})");
                        if (nonZeroBuffers == 0)
                        {
                            Console.WriteLine($"[AudioBeatListener] ⚠ STILL NO SIGNAL! Check:");
                            Console.WriteLine($"[AudioBeatListener]     - Is Rekordbox outputting to aggregate device?");
                            Console.WriteLine($"[AudioBeatListener]     - Does aggregate device include BlackHole 2ch?");
                            Console.WriteLine($"[AudioBeatListener]     - Did you grant microphone permissions to this app?");
                        }
                    }
                    // Removed periodic signal strength logging to reduce spam

                    ProcessAudioBuffer(buffer, bytesRead);
                }
                else if (bytesRead == 0)
                {
                    zeroByteReads++;
                    if (zeroByteReads > 10)
                    {
                        Console.WriteLine("[AudioBeatListener] ERROR: FFmpeg stream ended. No audio data received.");
                        Console.WriteLine("[AudioBeatListener] This usually means:");
                        Console.WriteLine("[AudioBeatListener]   - The audio device doesn't exist or can't be opened");
                        Console.WriteLine("[AudioBeatListener]   - Microphone permission was denied");
                        Console.WriteLine("[AudioBeatListener]   - The device is in use by another application exclusively");
                        break;
                    }

                    // Small delay to avoid tight loop
                    await Task.Delay(10);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AudioBeatListener] Error reading audio: {ex.Message}");
                break;
            }
        }

        Console.WriteLine($"[AudioBeatListener] Stopped reading. Total buffers: {totalBuffers}, Signal detected in: {nonZeroBuffers} ({(nonZeroBuffers * 100.0 / Math.Max(1, totalBuffers)):F1}%)");
    }

    /// <summary>
    /// Simple 2-pole low-pass filter for bass isolation
    /// </summary>
    private double ApplyLowPassFilter(double input)
    {
        // Compute filter coefficient (simplified Butterworth approximation)
        double rc = 1.0 / (2.0 * Math.PI * LpfCutoff);
        double dt = 1.0 / SampleRate;
        double alpha = dt / (rc + dt);
        
        // Two-pole filter for steeper rolloff
        _lpfState1 += alpha * (input - _lpfState1);
        _lpfState2 += alpha * (_lpfState1 - _lpfState2);
        
        return _lpfState2;
    }

    private void ProcessAudioBuffer(byte[] buffer, int bytesRead)
    {
        // Convert 16-bit PCM to float samples
        int sampleCount = bytesRead / 2;
        if (sampleCount == 0)
        {
            return;
        }

        // Apply low-pass filter and calculate bass energy
        double bassEnergy = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            short sample = BitConverter.ToInt16(buffer, i * 2);
            double normalized = sample / 32768.0;

            // Apply low-pass filter to isolate bass frequencies
            double bassSample = ApplyLowPassFilter(normalized);
            bassEnergy += bassSample * bassSample;
        }

        // RMS of bass frequencies
        double bassRms = Math.Sqrt(bassEnergy / sampleCount) * 1000;

        lock (_lock)
        {
            _bassEnergyHistory.Enqueue(bassRms);
            _energyHistoryForBpm.Enqueue(bassRms);

            if (_bassEnergyHistory.Count > HistorySize)
            {
                _bassEnergyHistory.Dequeue();
            }

            // Keep 2 seconds of energy data for BPM analysis
            if (_energyHistoryForBpm.Count > BpmAnalysisWindowSamples / (bytesRead / 2))
            {
                _energyHistoryForBpm.Dequeue();
            }

            if (_bassEnergyHistory.Count < HistorySize / 2)
            {
                return; // Need more data
            }

            // Perform autocorrelation-based BPM detection every ~0.5 seconds
            if (_energyHistoryForBpm.Count >= 20)
            {
                PerformBpmAnalysis();
            }

            // Calculate average and variance of bass energy
            double avgEnergy = _bassEnergyHistory.Average();
            double variance = _bassEnergyHistory.Sum(e => (e - avgEnergy) * (e - avgEnergy)) / _bassEnergyHistory.Count;
            double stdDev = Math.Sqrt(variance);

            // Adaptive threshold: use standard deviation for more robust detection
            double threshold = avgEnergy + (stdDev * BeatThreshold);

            // Minimum energy floor to avoid triggering on silence
            if (avgEnergy < 0.01) return;

            var now = _stopwatch.Elapsed.TotalSeconds;
            double timeSinceLastBeat = _lastBeatTime >= 0 ? now - _lastBeatTime : 999;

            // Update beat phase based on confirmed BPM
            if (_confirmedBpm > 0)
            {
                double beatInterval = 60.0 / _confirmedBpm;
                double deltaTime = timeSinceLastBeat;
                _beatPhase = (_beatPhase + (deltaTime / beatInterval)) % 1.0;
            }

            // Predict when the next beat should occur based on phase
            double expectedBeatPhase = 0.0; // Beat should occur at phase 0
            double phaseDiff = Math.Abs(_beatPhase - expectedBeatPhase);
            bool nearExpectedBeat = phaseDiff < 0.2 || phaseDiff > 0.8; // Within 20% of expected beat

            // Detect beat: energy spike above threshold AND (enough time since last beat OR near expected beat)
            if (bassRms > threshold && (timeSinceLastBeat >= MinBeatInterval || nearExpectedBeat))
            {
                if (_lastBeatTime >= 0 && timeSinceLastBeat <= MaxBeatInterval)
                {
                    // Track this beat interval for BPM calculation
                    _beatIntervals.Enqueue(timeSinceLastBeat);
                    if (_beatIntervals.Count > BpmHistorySize)
                    {
                        _beatIntervals.Dequeue();
                    }

                    // Calculate BPM from median of recent intervals (more robust than average)
                    if (_beatIntervals.Count >= 3)
                    {
                        var sortedIntervals = _beatIntervals.OrderBy(x => x).ToArray();
                        double medianInterval = sortedIntervals[sortedIntervals.Length / 2];
                        double instantBpm = 60.0 / medianInterval;

                        if (instantBpm >= 60 && instantBpm <= 200)
                        {
                            // Smooth BPM with heavier weighting on current value
                            _bpm = (_bpm * 0.6) + (instantBpm * 0.4);
                        }
                    }

                    // Phase correction: adjust phase based on when beat actually occurred
                    if (_confirmedBpm > 0)
                    {
                        _lastBeatPredictionError = phaseDiff;
                        _beatPhase = 0; // Reset phase on actual beat

                        // If we're consistently off, adjust the BPM slightly
                        if (Math.Abs(_lastBeatPredictionError) > 0.1)
                        {
                            double correction = _lastBeatPredictionError * PhaseCorrection;
                            _bpm *= (1.0 + correction * 0.01); // Small BPM adjustment
                        }
                    }
                }

                _lastBeatTime = now;

                // Use confirmed BPM if available, otherwise use reactive BPM
                double reportedBpm = _confirmedBpm > 0 ? _confirmedBpm : _bpm;
                var beat = new BeatInfo(reportedBpm, _beatIndex++);

                // Send beat to channel for processing
                _ = _channel.Writer.WriteAsync(beat);
            }
        }
    }

    /// <summary>
    /// Perform autocorrelation analysis to detect BPM from energy patterns
    /// This finds periodic patterns in the bass energy over time
    /// </summary>
    private void PerformBpmAnalysis()
    {
        var energyArray = _energyHistoryForBpm.ToArray();
        if (energyArray.Length < 40)
            return;

        // Autocorrelation to find periodicity
        // We'll check for periods corresponding to 60-200 BPM
        var autocorrelation = new List<(double lag, double correlation)>();

        // Each energy sample represents multiple audio samples
        // Estimate samples per energy reading
        double samplesPerEnergyReading = (double)BpmAnalysisWindowSamples / energyArray.Length;

        // Test lags corresponding to 60-200 BPM
        for (int bpm = 60; bpm <= 200; bpm += 2)
        {
            double beatInterval = 60.0 / bpm; // seconds per beat
            int lagSamples = (int)(beatInterval * SampleRate / samplesPerEnergyReading);

            if (lagSamples >= energyArray.Length - 1)
                continue;

            // Calculate autocorrelation at this lag
            double correlation = 0;
            int count = 0;
            for (int i = 0; i < energyArray.Length - lagSamples; i++)
            {
                correlation += energyArray[i] * energyArray[i + lagSamples];
                count++;
            }

            if (count > 0)
            {
                correlation /= count;
                autocorrelation.Add((bpm, correlation));
            }
        }

        // Find BPM with highest autocorrelation
        if (autocorrelation.Count > 0)
        {
            var bestMatch = autocorrelation.OrderByDescending(x => x.correlation).First();
            double detectedBpm = bestMatch.lag;

            // Add to candidates
            _bpmCandidates.Add(detectedBpm);
            if (_bpmCandidates.Count > 5)
            {
                _bpmCandidates.RemoveAt(0);
            }

            // Check for consistency - if we see similar BPM multiple times, confirm it
            if (_bpmCandidates.Count >= 3)
            {
                double avgCandidate = _bpmCandidates.Average();
                double variance = _bpmCandidates.Sum(b => Math.Pow(b - avgCandidate, 2)) / _bpmCandidates.Count;
                double stdDev = Math.Sqrt(variance);

                // If candidates are consistent (low variance), confirm the BPM
                if (stdDev < 5.0) // Within 5 BPM variance
                {
                    _bpmConfidenceCounter++;

                    if (_bpmConfidenceCounter >= BpmConfidenceThreshold)
                    {
                        double newConfirmedBpm = Math.Round(avgCandidate);

                        // Only update if significantly different
                        if (Math.Abs(newConfirmedBpm - _confirmedBpm) > 2.0)
                        {
                            _confirmedBpm = newConfirmedBpm;
                            Console.WriteLine($"[BPM Analysis] Confirmed BPM: {_confirmedBpm:F0} (autocorrelation: {bestMatch.correlation:F3})");
                        }
                    }
                }
                else
                {
                    _bpmConfidenceCounter = 0; // Reset if inconsistent
                }
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        try
        {
            Console.WriteLine("[AudioBeatListener] Stopping audio capture...");
            _ffmpegProcess?.Kill();
            _ffmpegProcess?.Dispose();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AudioBeatListener] Error disposing: {ex.Message}");
        }
    }
}

public sealed class HueBeatController
{
    private readonly LocalHueApi _api;
    private readonly List<SimpleLight> _lights;
    private List<string> _palette;
    private readonly int _percentageToChange;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Random _random = new();
    private int _beatCounter = 0;
    private readonly Dictionary<string, (double x, double y)> _lightColors = new();
    private int _nextColorChangeAt;
    private bool _isDimScheduled = false;
    private CancellationTokenSource? _dimCancellation;

    public HueBeatController(LocalHueApi api, List<SimpleLight> lights, List<string> palette, int lightsToChange = 1)
    {
        _api = api;
        _lights = lights;
        _palette = palette.Count > 0 ? palette : new List<string> { "FFFFFF" };
        _percentageToChange = Math.Max(1, Math.Min(lightsToChange, lights.Count)); // Clamp to 1..light count

        // Initialize light colors with palette colors
        InitializeLightColors();

        // Set first color change at a random interval between 5-10 beats
        _nextColorChangeAt = _random.Next(5, 11);
    }

    private void InitializeLightColors()
    {
        // Assign each light a color from the palette
        for (int i = 0; i < _lights.Count; i++)
        {
            var colorHex = _palette[i % _palette.Count];
            var rgb = new RGBColor(colorHex);
            var (x, y) = RgbToXy(rgb.R, rgb.G, rgb.B);
            _lightColors[_lights[i].Id] = (x, y);
        }
    }

    public void UpdatePalette(List<string> newPalette)
    {
        _palette = newPalette.Count > 0 ? newPalette : new List<string> { "FFFFFF" };
        // Reinitialize light colors with new palette
        InitializeLightColors();
    }

    public async Task OnBeatAsync(BeatInfo beat, CancellationToken token)
    {
        // Prevent overlapping requests when beats are very fast
        await _gate.WaitAsync(token);
        try
        {
            _beatCounter++;

            // Cancel any pending dim operation if a new beat arrives
            // This prevents API spam at high BPM
            if (_isDimScheduled)
            {
                _dimCancellation?.Cancel();
                _isDimScheduled = false;
            }

            // Check if it's time to change colors for some lights
            if (_beatCounter >= _nextColorChangeAt)
            {
                // How many lights to change color (based on slider)
                var lightsToChange = Math.Max(1, Math.Min(_percentageToChange, _lights.Count));

                // Randomly select lights to change color
                var selectedLights = _lights
                    .OrderBy(x => _random.Next())
                    .Take(lightsToChange)
                    .ToList();

                // Update their stored colors
                foreach (var light in selectedLights)
                {
                    var colorHex = _palette[_random.Next(_palette.Count)];
                    var rgb = new RGBColor(colorHex);
                    var (x, y) = RgbToXy(rgb.R, rgb.G, rgb.B);
                    _lightColors[light.Id] = (x, y);
                }

                // Set next color change at a random interval (5-10 beats from now)
                _nextColorChangeAt = _beatCounter + _random.Next(5, 11);

                Console.WriteLine($"[HueBeatController] Changed colors for {lightsToChange} lights. Next change in {_nextColorChangeAt - _beatCounter} beats.");
            }

            // Calculate time between beats based on BPM
            double beatInterval = 60000.0 / beat.Bpm; // milliseconds per beat

            // Flash ALL lights on every beat to full brightness
            // Send in small batches to avoid overwhelming the bridge
            const int batchSize = 5; // Send 5 lights at a time

            for (int i = 0; i < _lights.Count; i += batchSize)
            {
                var batch = _lights.Skip(i).Take(batchSize).ToList();
                var batchTasks = new List<Task>();

                foreach (var light in batch)
                {
                    var update = new UpdateLight().SetBrightness(100);
                    batchTasks.Add(_api.Light.UpdateAsync(Guid.Parse(light.Id), update));
                }

                try
                {
                    await Task.WhenAll(batchTasks);
                }
                catch (Exception ex)
                {
                    // Log but don't crash on API errors
                    Console.WriteLine($"[HueBeatController] Warning during flash batch: {ex.Message}");
                }

                // Small delay between batches to prevent overload (only if not last batch)
                if (i + batchSize < _lights.Count)
                {
                    await Task.Delay(5); // 5ms between batches
                }
            }

            // Schedule dimming
            int dimDelay = (int)(beatInterval * 0.35); // Dim after 35% of beat interval

            _dimCancellation = new CancellationTokenSource();
            _isDimScheduled = true;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(dimDelay, _dimCancellation.Token);

                    // Batch dim operations too
                    const int batchSize = 5;
                    for (int i = 0; i < _lights.Count; i += batchSize)
                    {
                        var batch = _lights.Skip(i).Take(batchSize).ToList();
                        var batchTasks = new List<Task>();

                        foreach (var light in batch)
                        {
                            var update = new UpdateLight().SetBrightness(20);
                            batchTasks.Add(_api.Light.UpdateAsync(Guid.Parse(light.Id), update));
                        }

                        try
                        {
                            await Task.WhenAll(batchTasks);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[HueBeatController] Warning during dim batch: {ex.Message}");
                        }

                        // Small delay between batches
                        if (i + batchSize < _lights.Count)
                        {
                            await Task.Delay(5, _dimCancellation.Token);
                        }
                    }

                    _isDimScheduled = false;
                }
                catch (OperationCanceledException)
                {
                    // Normal cancellation - next beat arrived
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[HueBeatController] Warning during dim: {ex.Message}");
                    _isDimScheduled = false;
                }
            }, token);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HueBeatController] Error updating lights: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static (double x, double y) RgbToXy(double r, double g, double b)
    {
        // Normalize RGB values (already 0-255)
        var red = r / 255.0;
        var green = g / 255.0;
        var blue = b / 255.0;

        // Apply gamma correction
        red = (red > 0.04045) ? Math.Pow((red + 0.055) / 1.055, 2.4) : (red / 12.92);
        green = (green > 0.04045) ? Math.Pow((green + 0.055) / 1.055, 2.4) : (green / 12.92);
        blue = (blue > 0.04045) ? Math.Pow((blue + 0.055) / 1.055, 2.4) : (blue / 12.92);

        // Convert to XYZ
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
