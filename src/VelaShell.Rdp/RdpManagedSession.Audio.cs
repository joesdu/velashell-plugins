using System.Threading.Channels;
using VelaShell.Rdp.Audio;
using VelaShell.Rdp.Channels;

namespace VelaShell.Rdp;

/// <summary>Optional audio diagnostics. Failures stop audio, while the desktop remains connected.</summary>
public interface IRdpAudioSource
{
    /// <summary>Raised on a background thread; the last failure is replayed to late subscribers.</summary>
    event Action<Exception>? AudioPlaybackFailed;
}

public sealed partial class RdpManagedSession : IRdpAudioSource
{
    private readonly record struct AudioMessage(byte[] Data, long ReceivedAt, long? FirstFragmentAt, long ReadTicks);
    private Channel<AudioMessage>? _audioQueue;
    private CancellationTokenSource? _audioStop;
    private Task? _audioWorker;
    private long _audioQueuedBytes;
    private readonly Lock _audioGate = new();
    private Exception? _audioFailure;
    private Action<Exception>? _audioHandlers;

    public event Action<Exception>? AudioPlaybackFailed
    {
        add
        {
            Exception? failure;
            lock (_audioGate)
            {
                _audioHandlers += value;
                failure = _audioFailure;
            }
            if (failure is not null)
            {
                try { value?.Invoke(failure); } catch { /* Observers cannot interrupt audio cleanup. */ }
            }
        }
        remove { lock (_audioGate) { _audioHandlers -= value; } }
    }

    internal void EnableAudio(bool playback, Func<IAudioOutput>? createOutput = null)
    {
        _audioQueue = Channel.CreateBounded<AudioMessage>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        _audioStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _audioWorker = Task.Run(async () =>
        {
            try
            {
                using var channel = new RdpsndChannel(
                    (pdu, ct) => Connection.SendVirtualChannelAsync("rdpsnd", pdu, ct),
                    playback ? (createOutput?.Invoke() ?? AudioOutput.Create(LogAudio)) : null, LogAudio);
                while (true)
                {
                    Task<bool> available = _audioQueue.Reader.WaitToReadAsync(_audioStop.Token).AsTask();
                    if (await Task.WhenAny(available, channel.PlaybackFailure).ConfigureAwait(false) == channel.PlaybackFailure)
                    {
                        throw await channel.PlaybackFailure.ConfigureAwait(false);
                    }

                    if (!await available.ConfigureAwait(false))
                    {
                        break;
                    }

                    while (_audioQueue.Reader.TryRead(out AudioMessage message))
                    {
                        _ = Interlocked.Add(ref _audioQueuedBytes, -message.Data.Length);
                        await channel.ProcessAsync(message.Data, message.ReceivedAt, _audioStop.Token, message.FirstFragmentAt, message.ReadTicks).ConfigureAwait(false);
                    }
                }
                await channel.DrainAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_audioStop.IsCancellationRequested) { }
            catch (Exception ex) { FailAudio(ex); }
            finally
            {
                while (_audioQueue.Reader.TryRead(out AudioMessage pending))
                {
                    _ = Interlocked.Add(ref _audioQueuedBytes, -pending.Data.Length);
                }
            }
        });
    }

    internal void ReceiveAudio(byte[] data, long? firstFragmentAt = null)
    {
        if (_audioStop?.IsCancellationRequested != false) { return; }
        long queued = Interlocked.Add(ref _audioQueuedBytes, data.Length);
        if (data.Length > ushort.MaxValue + 4 || queued > 1024 * 1024 || _audioQueue is null)
        {
            _ = Interlocked.Add(ref _audioQueuedBytes, -data.Length);
            FailAudio(new IOException("RDP audio queue capacity exceeded; reconnect to resume audio."));
            return;
        }

        try
        {
            // The virtual-channel callback is synchronous. Blocking only when the bounded queue is
            // full applies TCP backpressure and preserves RDPSND PDU order instead of dropping a wave.
            var message = new AudioMessage(data, Environment.TickCount64, firstFragmentAt, Connection.PumpReadTicks);
            if (!_audioQueue.Writer.TryWrite(message))
            {
                _audioQueue.Writer.WriteAsync(message, _audioStop.Token)
                    .AsTask().GetAwaiter().GetResult();
            }
        }
        catch (Exception error) when (error is OperationCanceledException or ChannelClosedException)
        {
            _ = Interlocked.Add(ref _audioQueuedBytes, -data.Length);
            if (!_audioStop.IsCancellationRequested) { FailAudio(error); }
        }
    }

    private void FailAudio(Exception error)
    {
        Action<Exception>? handlers;
        lock (_audioGate)
        {
            if (_audioFailure is not null) { return; }
            _audioFailure = error;
            handlers = _audioHandlers;
        }
        _ = (_audioQueue?.Writer.TryComplete());
        _audioStop?.Cancel();
        LogAudio($"playback stopped: {error.Message}");
        try { handlers?.Invoke(error); } catch { /* Audio errors must not stop the desktop. */ }
    }

    private void LogAudio(string message)
    {
        try { _driveLog?.Invoke($"RDPSND {message}"); }
        catch { /* Diagnostics must not interrupt audio cleanup. */ }
    }
}
