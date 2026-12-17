using System.Runtime.InteropServices;

namespace PcRemote;

internal sealed class CursorSmoother : IDisposable
{
    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private readonly object _lock = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;

    private double _remX;
    private double _remY;
    private double _fracX;
    private double _fracY;
    private volatile bool _disposed;

    public CursorSmoother()
    {
        _thread = new Thread(RunLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "CursorSmoother"
        };
        _thread.Start();
    }

    public void AddDelta(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        lock (_lock)
        {
            _remX += dx;
            _remY += dy;
        }
        _signal.Set();
    }

    public void FlushImmediate()
    {
        int ix, iy;
        lock (_lock)
        {
            double totalX = _remX + _fracX;
            double totalY = _remY + _fracY;
            ix = (int)Math.Truncate(totalX);
            iy = (int)Math.Truncate(totalY);
            _remX = 0;
            _remY = 0;
            _fracX = totalX - ix;
            _fracY = totalY - iy;
        }
        if (ix != 0 || iy != 0)
            WinInput.MoveMouse(ix, iy);
    }

    private void RunLoop()
    {
        while (!_disposed)
        {
            _signal.WaitOne();
            if (_disposed) break;

            bool hasMore;
            lock (_lock)
            {
                hasMore = Math.Abs(_remX) >= 0.01 || Math.Abs(_remY) >= 0.01;
            }
            if (!hasMore) continue;

            timeBeginPeriod(1);
            try
            {
                while (!_disposed)
                {
                    int ix = 0, iy = 0;
                    bool keepGoing;
                    lock (_lock)
                    {
                        double sx = Math.Abs(_remX) < 1.5 ? _remX : _remX * 0.52;
                        double sy = Math.Abs(_remY) < 1.5 ? _remY : _remY * 0.52;

                        _remX -= sx;
                        _remY -= sy;
                        _fracX += sx;
                        _fracY += sy;

                        ix = (int)Math.Truncate(_fracX);
                        iy = (int)Math.Truncate(_fracY);
                        _fracX -= ix;
                        _fracY -= iy;

                        keepGoing = Math.Abs(_remX) >= 0.01 || Math.Abs(_remY) >= 0.01;
                    }

                    if (ix != 0 || iy != 0)
                        WinInput.MoveMouse(ix, iy);

                    if (!keepGoing) break;
                    Thread.Sleep(1);
                }
            }
            finally
            {
                timeEndPeriod(1);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _signal.Set();
        _thread.Join(200);
        _signal.Dispose();
    }
}
