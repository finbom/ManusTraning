using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ManusReader.Models;
using NAudio.Wave;

namespace ManusReader.Services;

// Shared playback for the local AI voices (Piper, Kokoro): renders a line to
// 16-bit mono PCM and plays it through the default audio device.
public abstract class PcmTtsService : ITtsService
{
    private CancellationTokenSource? _cts;
    private WaveOutEvent? _player;
    private TaskCompletionSource<bool>? _tcs;

    public abstract bool IsConfigured { get; }
    protected abstract int SampleRate { get; }
    protected abstract byte[] RenderPcm(string text, VoiceProfile profile, CancellationToken ct);

    public async Task SpeakAsync(string text, VoiceProfile profile)
    {
        StopSpeaking();
        var cts = _cts = new CancellationTokenSource();

        byte[] pcm;
        // WaitAsync: return at once when stopped, even if the engine is mid-line.
        try { pcm = await Task.Run(() => RenderPcm(text, profile, cts.Token)).WaitAsync(cts.Token); }
        catch (OperationCanceledException) { return; }

        if (cts.IsCancellationRequested || pcm.Length == 0) return;

        var tcs = _tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = _player = new WaveOutEvent();
        player.Init(new RawSourceWaveStream(new MemoryStream(pcm), new WaveFormat(SampleRate, 16, 1)));
        player.PlaybackStopped += (_, _) => tcs.TrySetResult(true);
        player.Play();

        await tcs.Task;
        if (ReferenceEquals(_player, player)) _player = null;
        player.Dispose();
    }

    public void StopSpeaking()
    {
        _cts?.Cancel();
        _cts = null;
        _player?.Stop(); // raises PlaybackStopped → SpeakAsync completes and disposes
        _player = null;
        _tcs?.TrySetResult(false);
        _tcs = null;
    }

    public void Dispose()
    {
        StopSpeaking();
        GC.SuppressFinalize(this);
    }
}
