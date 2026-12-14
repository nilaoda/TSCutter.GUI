using System;
using System.Threading;

namespace TSCutter.FFmpeg.Media;

internal sealed class MediaReadDeadline(
    TimeSpan timeout,
    CancellationToken cancellationToken,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly long startedAt = (timeProvider ?? TimeProvider.System).GetTimestamp();

    public bool ShouldInterrupt => cancellationToken.IsCancellationRequested ||
        clock.GetElapsedTime(startedAt) >= timeout;

    public void ThrowIfInterrupted()
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ShouldInterrupt)
            throw new MediaReadTimeoutException();
    }
}

public sealed class IncompleteMatroskaSeekException(Exception innerException)
    : Exception("Unable to seek in the incomplete MKV file. Its duration or seek index may be invalid.", innerException);

public sealed class MediaReadTimeoutException()
    : TimeoutException("Reading the video timed out. Try seeking to another position or check whether the file is encrypted or damaged.");
