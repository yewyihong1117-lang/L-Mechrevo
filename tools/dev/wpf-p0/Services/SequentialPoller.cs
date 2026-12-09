using System;
using System.Threading;
using System.Threading.Tasks;

namespace L_Mechrevo.WpfP0.Services;

/// <summary>
/// 顺序轮询泵：一个 <see cref="PeriodicTimer" /> 驱动，<see cref="SemaphoreSlim" />(1,1) 保证
/// 同一时刻只有一次读取在跑；上一拍还没结束时本拍直接跳过（不排队、不重叠）。
/// <para>轮询体在后台线程执行；需要碰 UI 时由调用方用
/// <c>Dispatcher.InvokeAsync(..., DispatcherPriority.Background)</c> 只把结果送回去。</para>
/// </summary>
internal sealed class SequentialPoller
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly Func<CancellationToken, Task> _work;
    private readonly Func<bool>? _shouldRun;
    private long _intervalTicks;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    internal SequentialPoller(TimeSpan interval, Func<CancellationToken, Task> work, Func<bool>? shouldRun = null)
    {
        _intervalTicks = interval.Ticks;
        _work = work;
        _shouldRun = shouldRun;
    }

    /// <summary>轮询间隔；运行中修改会在下一拍重建计时器。</summary>
    internal TimeSpan Interval
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _intervalTicks));
        set => Interlocked.Exchange(ref _intervalTicks, value.Ticks);
    }

    internal bool IsRunning
    {
        get
        {
            Task? loop = _loop;
            return loop != null && !loop.IsCompleted;
        }
    }

    internal void Start()
    {
        lock (_sync)
        {
            if (IsRunning)
            {
                return;
            }
            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;
            _loop = Task.Run(() => RunAsync(token));
        }
    }

    internal void Stop()
    {
        lock (_sync)
        {
            CancellationTokenSource? cts = _cts;
            _cts = null;
            if (cts == null)
            {
                return;
            }
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
        }
    }

    /// <summary>恢复可见后立刻补一拍（不等待下一个周期）；上一拍未完成则忽略。</summary>
    internal void Poke()
    {
        CancellationTokenSource? cts = _cts;
        if (cts == null)
        {
            return;
        }
        CancellationToken token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                if (_shouldRun != null && !_shouldRun())
                {
                    return;
                }
                if (!await _tickGate.WaitAsync(0, token).ConfigureAwait(false))
                {
                    return;
                }
                try
                {
                    await _work(token).ConfigureAwait(false);
                }
                finally
                {
                    _tickGate.Release();
                }
            }
            catch
            {
                // 补拍失败不影响后续周期。
            }
        }, token);
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                TimeSpan interval = Interval;
                using (PeriodicTimer timer = new(interval))
                {
                    while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                    {
                        if (Interval != interval)
                        {
                            break;
                        }
                        if (_shouldRun != null && !_shouldRun())
                        {
                            continue;
                        }
                        if (!await _tickGate.WaitAsync(0, token).ConfigureAwait(false))
                        {
                            // 上一拍还在跑：直接跳过本拍，避免重叠。
                            continue;
                        }
                        try
                        {
                            await _work(token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch
                        {
                            // 单拍异常不能终止轮询。
                        }
                        finally
                        {
                            _tickGate.Release();
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
