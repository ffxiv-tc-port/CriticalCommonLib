using System;
using System.Collections.Generic;

namespace CriticalCommonLib.MarketBoard;

/// <summary>呼叫端這一批先問該怎麼處理。</summary>
public enum PrecheckCooldownGate
{
    /// <summary>不在冷卻：照常先問。</summary>
    Allow,

    /// <summary>冷卻中、到了探針時間：這一批照常先問，結果決定解除或維持冷卻。</summary>
    Probe,

    /// <summary>冷卻中：不先問、整組完整抓取。</summary>
    Skip,
}

/// <summary>
/// 每個世界「先問上傳時間」的冷卻。純邏輯、不碰 Dalamud；內部自己鎖。
/// 契約：冷卻中每 <see cref="ProbeInterval"/> 最多放行一批當探針（<see cref="Check"/> 回 Probe 時就把下一次排好）；
/// 探針或任何先問成功＝<see cref="Release"/> 解除；失敗＝<see cref="Enter"/> 重新起算 <see cref="Duration"/>。
/// 冷卻到期不主動清掉，留到下一次先問的成敗決定記成「解除」或「再進冷卻」。
/// </summary>
public sealed class PrecheckCooldown
{
    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ProbeInterval = TimeSpan.FromMinutes(5);

    private readonly Dictionary<uint, (DateTime Until, DateTime NextProbe)> _worlds = new();
    private readonly object _gate = new();

    public PrecheckCooldownGate Check(uint worldId, DateTime now)
    {
        lock (_gate)
        {
            if (!_worlds.TryGetValue(worldId, out var state) || now >= state.Until)
            {
                return PrecheckCooldownGate.Allow;
            }

            if (now < state.NextProbe)
            {
                return PrecheckCooldownGate.Skip;
            }

            _worlds[worldId] = (state.Until, now + ProbeInterval);
            return PrecheckCooldownGate.Probe;
        }
    }

    /// <summary>進入或延長冷卻。回 true＝這次是新進入（原本不在冷卻或已到期）。</summary>
    public bool Enter(uint worldId, DateTime now)
    {
        lock (_gate)
        {
            var entered = !_worlds.TryGetValue(worldId, out var state) || now >= state.Until;
            _worlds[worldId] = (now + Duration, now + ProbeInterval);
            return entered;
        }
    }

    /// <summary>先問成功。回 true＝原本有冷卻紀錄（含已到期未清的）。</summary>
    public bool Release(uint worldId)
    {
        lock (_gate)
        {
            return _worlds.Remove(worldId);
        }
    }
}
