using System.Collections.Generic;

namespace CriticalCommonLib.MarketBoard;

/// <summary>
/// 每個世界「先問上傳時間」連續失敗幾次。純邏輯、不碰 Dalamud；內部自己鎖。
/// 契約：同一世界連續失敗達 <see cref="Threshold"/> 次起，每次失敗都回 true（呼叫端進入或延長冷卻）；
/// 只有先問成功才歸零（冷卻期間只放 <see cref="PrecheckCooldown"/> 的探針，所以探針失敗或冷卻結束後再失敗一次就延長或再進冷卻）。
/// </summary>
public sealed class PrecheckFailureStreak
{
    public const int Threshold = 2;

    private readonly Dictionary<uint, int> _streak = new();
    private readonly object _gate = new();

    /// <summary>回 true＝這次失敗後該世界要冷卻。</summary>
    public bool RecordFailure(uint worldId)
    {
        lock (_gate)
        {
            _streak.TryGetValue(worldId, out var n);
            n++;
            _streak[worldId] = n;
            return n >= Threshold;
        }
    }

    public void RecordSuccess(uint worldId)
    {
        lock (_gate)
        {
            _streak.Remove(worldId);
        }
    }

    public int Count(uint worldId)
    {
        lock (_gate)
        {
            return _streak.TryGetValue(worldId, out var n) ? n : 0;
        }
    }
}
