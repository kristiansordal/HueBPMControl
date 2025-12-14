using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HueApi.ColorConverters;
using HueApi.Entertainment.Models;
using HueApi.Entertainment.Extensions;

namespace HueHapi;

public sealed class EntertainmentBeatController : IDisposable
{
    private readonly StreamingGroup _streamingGroup;
    private readonly EntertainmentLayer _baseLayer;
    private List<string> _palette;
    private int _lightsToFlash;
    private readonly Random _random = new();
    private int _beatCounter = 0;
    private readonly Dictionary<int, RGBColor> _lightColors = new();
    private readonly Dictionary<int, double> _lightBrightness = new();
    private int _nextColorChangeAt;
    private bool _disposed = false;
    private CancellationTokenSource? _fadeOutCancellation;

    // Configurable brightness parameters
    private double _minBrightness = 0.5;   // Minimum brightness during dim (50%)
    private double _maxBrightness = 1.0;   // Maximum brightness on beat (100%)
    private const int FADE_STEPS = 40;     // More steps = smoother fade (at 50Hz update rate)
    private const double FADE_START_PERCENT = 0.05; // Start fading after 5% of beat interval (faster attack)

    // Color palette cycling
    private List<List<string>> _palettes = new();
    private int _currentPaletteIndex = 0;
    private DateTime _lastPaletteSwitch = DateTime.UtcNow;
    private int _paletteSwitchIntervalSeconds = 60;  // Default: 60 seconds
    private int _paletteSwitchVarianceSeconds = 15;  // Default: ±15 seconds
    private int _nextPaletteSwitchSeconds = 60;

    // Callback for when palette switches
    public event Action<int>? OnPaletteSwitched;

    public EntertainmentBeatController(StreamingGroup streamingGroup, EntertainmentLayer baseLayer, List<string> palette, int lightsToFlash = 1)
    {
        _streamingGroup = streamingGroup;
        _baseLayer = baseLayer;
        _palette = palette.Count > 0 ? palette : new List<string> { "FFFFFF" };
        _lightsToFlash = Math.Max(1, Math.Min(lightsToFlash, _baseLayer.Count()));

        // Initialize with single palette (for backwards compatibility)
        _palettes.Add(_palette);
        CalculateNextPaletteSwitch();

        // Initialize light colors and brightness
        int lightIndex = 0;
        foreach (var light in _baseLayer)
        {
            var colorHex = _palette[lightIndex % _palette.Count];
            _lightColors[light.Id] = new RGBColor(colorHex);
            _lightBrightness[light.Id] = _minBrightness;

            // Set initial state
            light.State.SetBrightness(_minBrightness);
            light.State.SetRGBColor(_lightColors[light.Id]);
            lightIndex++;
        }

        // Set first color change at a random interval between 3-6 beats (faster changes)
        _nextColorChangeAt = _random.Next(3, 7);
    }

    /// <summary>
    /// Update how many lights flash on each beat
    /// </summary>
    public void UpdateLightsToFlash(int count)
    {
        _lightsToFlash = Math.Max(1, Math.Min(count, _baseLayer.Count()));
    }

    /// <summary>
    /// Update the color palette
    /// </summary>
    public void UpdatePalette(List<string> newPalette)
    {
        _palette = newPalette.Count > 0 ? newPalette : new List<string> { "FFFFFF" };
    }

    /// <summary>
    /// Update brightness levels
    /// </summary>
    public void UpdateBrightness(double minBrightness, double maxBrightness)
    {
        _minBrightness = Math.Clamp(minBrightness, 0.0, 0.5);
        _maxBrightness = Math.Clamp(maxBrightness, 0.2, 1.0);

        // Ensure min < max
        if (_minBrightness >= _maxBrightness)
        {
            _minBrightness = _maxBrightness - 0.1;
            if (_minBrightness < 0) _minBrightness = 0;
        }
    }

    /// <summary>
    /// Set multiple palettes to cycle through
    /// </summary>
    public void SetPalettes(List<List<string>> palettes)
    {
        if (palettes == null || palettes.Count == 0)
        {
            _palettes = new List<List<string>> { new List<string> { "FFFFFF" } };
        }
        else
        {
            _palettes = palettes.Where(p => p.Count > 0).ToList();
            if (_palettes.Count == 0)
            {
                _palettes.Add(new List<string> { "FFFFFF" });
            }
        }

        _currentPaletteIndex = 0;
        _palette = _palettes[_currentPaletteIndex];
        _lastPaletteSwitch = DateTime.UtcNow;
        CalculateNextPaletteSwitch();
    }

    /// <summary>
    /// Configure palette switching timing
    /// </summary>
    public void ConfigurePaletteSwitching(int intervalSeconds, int varianceSeconds)
    {
        _paletteSwitchIntervalSeconds = Math.Max(10, intervalSeconds);
        _paletteSwitchVarianceSeconds = Math.Max(0, varianceSeconds);
        CalculateNextPaletteSwitch();
    }

    /// <summary>
    /// Calculate when next palette switch should occur
    /// </summary>
    private void CalculateNextPaletteSwitch()
    {
        var variance = _random.Next(-_paletteSwitchVarianceSeconds, _paletteSwitchVarianceSeconds + 1);
        _nextPaletteSwitchSeconds = _paletteSwitchIntervalSeconds + variance;
    }

    /// <summary>
    /// Check if it's time to switch palettes and do so if needed
    /// </summary>
    private void CheckPaletteSwitch()
    {
        if (_palettes.Count <= 1)
            return;

        var timeSinceLastSwitch = (DateTime.UtcNow - _lastPaletteSwitch).TotalSeconds;

        if (timeSinceLastSwitch >= _nextPaletteSwitchSeconds)
        {
            // Switch to next palette
            _currentPaletteIndex = (_currentPaletteIndex + 1) % _palettes.Count;
            _palette = _palettes[_currentPaletteIndex];
            _lastPaletteSwitch = DateTime.UtcNow;
            CalculateNextPaletteSwitch();

            // Notify listeners about the palette switch
            OnPaletteSwitched?.Invoke(_currentPaletteIndex);
        }
    }

    public async Task OnBeatAsync(BeatInfo beat, CancellationToken token)
    {
        if (_disposed) return;

        try
        {
            _beatCounter++;

            // Check if it's time to switch to the next palette
            CheckPaletteSwitch();

            // Cancel any pending fade operation - new beat takes priority
            _fadeOutCancellation?.Cancel();
            _fadeOutCancellation = new CancellationTokenSource();

            // Select which lights to flash this beat
            var lightsToFlash = _baseLayer
                .OrderBy(x => _random.Next())
                .Take(_lightsToFlash)
                .ToList();

            // Check if it's time to change colors - all flashing lights get the SAME new color
            if (_beatCounter >= _nextColorChangeAt)
            {
                // Pick one new color for ALL lights that are flashing together
                var newColorHex = _palette[_random.Next(_palette.Count)];
                var newColor = new RGBColor(newColorHex);

                foreach (var light in lightsToFlash)
                {
                    _lightColors[light.Id] = newColor;
                }

                // Next color change in 3-6 beats (fast changes)
                _nextColorChangeAt = _beatCounter + _random.Next(3, 7);
            }

            // INSTANT flash to full brightness for selected lights (all same color)
            foreach (var light in lightsToFlash)
            {
                var color = _lightColors[light.Id];
                light.State.SetBrightness(_maxBrightness);
                light.State.SetRGBColor(color);
                _lightBrightness[light.Id] = _maxBrightness;
            }

            // Calculate timing based on BPM
            double beatInterval = 60000.0 / beat.Bpm;

            // Start the smooth fade out after a short delay
            var fadeToken = _fadeOutCancellation.Token;
            _ = FadeOutAsync(lightsToFlash, beatInterval, fadeToken);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[BeatController] Error: {ex.Message}");
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// Smooth fade with ease-out curve for natural-looking transitions
    /// </summary>
    private async Task FadeOutAsync(List<EntertainmentLight> lights, double beatInterval, CancellationToken token)
    {
        try
        {
            // Short delay to let the flash be visible
            int initialDelay = (int)(beatInterval * FADE_START_PERCENT);
            await Task.Delay(initialDelay, token);

            if (_disposed || token.IsCancellationRequested) return;

            // Calculate fade timing - use most of the beat interval for smooth fade
            double fadeTime = beatInterval * (1.0 - FADE_START_PERCENT) * 0.95;
            int stepDelay = Math.Max(10, (int)(fadeTime / FADE_STEPS)); // Min 10ms per step
            double brightnessRange = _maxBrightness - _minBrightness;

            // Smooth exponential ease-out curve
            for (int step = 1; step <= FADE_STEPS; step++)
            {
                if (_disposed || token.IsCancellationRequested) return;

                // Progress from 0 to 1
                double t = (double)step / FADE_STEPS;

                // Exponential ease-out curve for smooth natural fade
                double easedT = 1.0 - Math.Pow(1.0 - t, 3.0);

                // Calculate target brightness
                double targetBrightness = _maxBrightness - (brightnessRange * easedT);
                targetBrightness = Math.Max(_minBrightness, targetBrightness);

                foreach (var light in lights)
                {
                    light.State.SetBrightness(targetBrightness);
                    _lightBrightness[light.Id] = targetBrightness;
                }

                await Task.Delay(stepDelay, token);
            }

            // Ensure we end at minimum brightness
            foreach (var light in lights)
            {
                light.State.SetBrightness(_minBrightness);
                _lightBrightness[light.Id] = _minBrightness;
            }
        }
        catch (OperationCanceledException)
        {
            // Normal - new beat arrived, next flash takes over
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _fadeOutCancellation?.Cancel();
        _fadeOutCancellation?.Dispose();
    }
}
