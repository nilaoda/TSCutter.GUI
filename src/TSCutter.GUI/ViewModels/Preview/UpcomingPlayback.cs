using System.Threading;
using System.Threading.Tasks;
using TSCutter.GUI.Player;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>为 <see cref="Piece"/> 提前准备的播放会话。</summary>
internal sealed class UpcomingPlayback(int piece, CancellationTokenSource cancellation, Task<PlaybackSession> session)
{
    public int Piece { get; } = piece;
    public CancellationTokenSource Cancellation { get; } = cancellation;
    public Task<PlaybackSession> Session { get; } = session;
}
