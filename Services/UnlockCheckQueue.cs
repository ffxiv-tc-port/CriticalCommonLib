using System;
using System.Collections.Generic;

namespace CriticalCommonLib.Services;

/// <summary>
/// 解鎖檢查佇列每幀處理一段。純邏輯、不碰 Dalamud；非執行緒安全（只在框架執行緒用）。
/// 契約：每次最多處理 <c>maxPerStep</c> 件；某件回 null（遊戲資料還沒載入）就停在那件、下一幀從它重來；
/// 佇列在這一步被清空時回 <see cref="StepResult.Finished"/>（呼叫端只在這時送一次「全部檢查完」）。
/// 刻意用迴圈不用遞迴：登入時一次排入四千多件，遞迴在未最佳化的 JIT 碼上每件佔一層堆疊。
/// </summary>
public static class UnlockCheckQueue
{
    public enum StepResult
    {
        Idle,
        Waiting,
        Budget,
        Finished,
        Aborted,
    }

    /// <param name="check">回 null＝資料還沒載入、留在佇列；true＝已解鎖。</param>
    /// <param name="abort">回 true 時清空佇列不再處理（登出）；只在某件有結果時才問。</param>
    public static StepResult Step(Queue<uint> queue, int maxPerStep, Func<uint, bool?> check, Func<bool> abort,
        Action<uint> onUnlocked)
    {
        if (queue.Count == 0)
        {
            return StepResult.Idle;
        }

        for (var processed = 0; processed < maxPerStep; processed++)
        {
            if (!queue.TryPeek(out var itemId))
            {
                return StepResult.Idle;
            }

            var unlocked = check(itemId);
            if (unlocked == null)
            {
                return StepResult.Waiting;
            }

            if (abort())
            {
                queue.Clear();
                return StepResult.Aborted;
            }

            queue.Dequeue();
            if (unlocked == true)
            {
                onUnlocked(itemId);
            }

            if (queue.Count == 0)
            {
                return StepResult.Finished;
            }
        }

        return StepResult.Budget;
    }
}
