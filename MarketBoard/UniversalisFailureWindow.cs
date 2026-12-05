using System;
using System.Collections.Generic;

namespace CriticalCommonLib.MarketBoard;

/// <summary>
/// 一個世界對 universalis 的暫時性失敗統計與退避。純邏輯、不碰 Dalamud；非執行緒安全（呼叫端自己鎖）。
/// 契約：<see cref="Window"/> 內失敗至少 <see cref="MinFailures"/> 次、且占該窗請求至少 <see cref="MinFailureRatio"/> 就退避；
/// 退避時間 <see cref="BaseBackoff"/>·2^級數、上限 <see cref="MaxBackoff"/>；成功時距上次失敗已滿 <see cref="LevelResetAfter"/> 才從頭算
/// （只在成功時歸零：一直失敗的話停在上限，不會每隔一小時又從 5 分鐘開始）。
/// 失敗與成功交錯也會累計（不看連續次數）；退避中不重複觸發。
/// </summary>
public sealed class UniversalisFailureWindow
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public const int MinFailures = 3;
    public const double MinFailureRatio = 0.2;
    public static readonly TimeSpan BaseBackoff = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(60);
    public static readonly TimeSpan LevelResetAfter = TimeSpan.FromHours(1);

    private readonly Queue<(DateTime At, bool Failed)> _events = new();
    private int _failuresInWindow;
    private DateTime _lastFailure = DateTime.MinValue;

    /// <summary>下一次觸發用的級數（0＝<see cref="BaseBackoff"/>）。</summary>
    public int Level { get; private set; }

    public DateTime BackoffUntil { get; private set; } = DateTime.MinValue;

    public int FailuresInWindow => _failuresInWindow;

    public int RequestsInWindow => _events.Count;

    public bool InBackoff(DateTime now) => now < BackoffUntil;

    public void RecordSuccess(DateTime now)
    {
        Prune(now);
        ResetLevelIfQuiet(now);
        _events.Enqueue((now, false));
    }

    /// <summary>記一次暫時性失敗。這次觸發退避時回傳退避長度，否則回 null。</summary>
    public TimeSpan? RecordFailure(DateTime now)
    {
        Prune(now);
        _events.Enqueue((now, true));
        _failuresInWindow++;
        _lastFailure = now;
        if (InBackoff(now)
            || _failuresInWindow < MinFailures
            || _failuresInWindow < MinFailureRatio * _events.Count)
        {
            return null;
        }

        var ticks = Math.Min(MaxBackoff.Ticks, BaseBackoff.Ticks << Math.Min(Level, 16));
        var duration = TimeSpan.FromTicks(ticks);
        BackoffUntil = now + duration;
        Level++;
        return duration;
    }

    private void ResetLevelIfQuiet(DateTime now)
    {
        if (_lastFailure != DateTime.MinValue && now - _lastFailure >= LevelResetAfter)
        {
            Level = 0;
        }
    }

    private void Prune(DateTime now)
    {
        var cutoff = now - Window;
        while (_events.Count > 0 && _events.Peek().At < cutoff)
        {
            if (_events.Dequeue().Failed)
            {
                _failuresInWindow--;
            }
        }
    }
}
