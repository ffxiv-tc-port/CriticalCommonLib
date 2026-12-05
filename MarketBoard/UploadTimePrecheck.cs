using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace CriticalCommonLib.MarketBoard;

// 本檔假設與契約（背景更新先問上傳時間；純邏輯＋基準檔讀寫，不碰 Dalamud）：
// - 上傳時間沒變＝掛單與成交紀錄都沒變；快取裡唯一會隨時間變的衍生值是「N 日成交數」，由 UploadBaseline 在本機重算。
// - 任何算不出來、對不上、問不到的情況都退回完整抓取（＝改前做法），不會拿舊資料冒充新資料。
// - 「先問」本身要花一次請求；PrecheckBudget 保證整場累計的請求數不超過改前做法，最多多一次試探，
//   再加回應沒有時間的學習成本 PrecheckBudget.FreeLearningRequests 次。
// - 對方認不得或回應沒有時間的（道具, 世界）記進 PrecheckExclusions，本場不再先問。

/// <summary>N 日成交數的時間窗。<see cref="MarketPricing.FromApi(PricingAPIResponse, uint, int, DateTime)"/> 與基準重算共用，判斷式必須一致。</summary>
public static class SaleWindow
{
    public static bool Contains(int timestampUnixSeconds, DateTime now, int windowDays)
    {
        return DateTimeOffset.FromUnixTimeSeconds(timestampUnixSeconds).LocalDateTime >= now.AddDays(-windowDays);
    }
}

/// <summary>
/// 一個（道具, 世界）上次完整抓取時的比較基準。不可變；執行緒間只交換整個物件。
/// <see cref="OldestSales"/>＝當時在時間窗內的成交時間由舊到新的前 <see cref="MaxStoredSales"/> 筆，<see cref="SaleTotal"/>＝窗內總筆數。
/// </summary>
public sealed class UploadBaseline
{
    public const int MaxStoredSales = 16;

    public long UploadTimeMs { get; }
    public long FetchedAtUnixMs { get; }

    /// <summary>快取那筆 <see cref="MarketPricing.LastUpdate"/> 的 Ticks；對不上＝快取與基準不是同一次抓取。</summary>
    public long StampTicks { get; }
    public int WindowDays { get; }
    public int SaleTotal { get; }
    public int[] OldestSales { get; }

    public UploadBaseline(long uploadTimeMs, long fetchedAtUnixMs, long stampTicks, int windowDays, int saleTotal, int[] oldestSales)
    {
        UploadTimeMs = uploadTimeMs;
        FetchedAtUnixMs = fetchedAtUnixMs;
        StampTicks = stampTicks;
        WindowDays = windowDays;
        SaleTotal = saleTotal;
        OldestSales = oldestSales;
    }

    /// <summary>
    /// 完整抓取後建立基準。沒有上傳時間、成交紀錄請求失敗、或取回筆數頂到上限（成交數只是下界）時回 null＝這件不先問。
    /// </summary>
    public static UploadBaseline? FromFetch(long? uploadTimeMs, RecentHistory[]? history, bool historyOk, bool historyTruncated,
        DateTime fetchedAt, int windowDays)
    {
        if (MissReason(uploadTimeMs, historyOk, historyTruncated) != BaselineMiss.None)
        {
            return null;
        }

        var inWindow = new List<int>();
        if (history != null)
        {
            foreach (var sale in history)
            {
                if (sale != null && SaleWindow.Contains(sale.timestamp, fetchedAt, windowDays))
                {
                    inWindow.Add(sale.timestamp);
                }
            }
        }

        inWindow.Sort();
        var kept = inWindow.Count > MaxStoredSales ? inWindow.GetRange(0, MaxStoredSales) : inWindow;
        return new UploadBaseline(uploadTimeMs.Value, new DateTimeOffset(fetchedAt).ToUnixTimeMilliseconds(),
            fetchedAt.Ticks, windowDays, inWindow.Count, kept.ToArray());
    }

    /// <summary>
    /// <see cref="FromFetch"/> 為什麼建不出基準；三個條件可能同時成立，依此順序只回第一個。
    /// 成交紀錄請求失敗時上傳時間也少了一個來源，所以排在「沒有上傳時間」之前。
    /// </summary>
    public static BaselineMiss MissReason(long? uploadTimeMs, bool historyOk, bool historyTruncated)
    {
        if (!historyOk)
        {
            return BaselineMiss.HistoryFailed;
        }

        if (uploadTimeMs is not > 0)
        {
            return BaselineMiss.NoUploadTime;
        }

        return historyTruncated ? BaselineMiss.HistoryTruncated : BaselineMiss.None;
    }

    /// <summary>此刻的 N 日成交數；存的那幾筆全部出窗而總數比存的多時算不出，回 null。</summary>
    public int? SaleCountAt(DateTime now)
    {
        var exited = 0;
        while (exited < OldestSales.Length && !SaleWindow.Contains(OldestSales[exited], now, WindowDays))
        {
            exited++;
        }

        if (exited == OldestSales.Length && SaleTotal > OldestSales.Length)
        {
            return null;
        }

        return SaleTotal - exited;
    }

    /// <summary>確認沒變之後：快取那筆換了新的 LastUpdate，其餘不變（成交數由 <see cref="SaleCountAt"/> 每次重算）。</summary>
    public UploadBaseline WithStamp(DateTime stamp)
    {
        return new UploadBaseline(UploadTimeMs, FetchedAtUnixMs, stamp.Ticks, WindowDays, SaleTotal, OldestSales);
    }
}

/// <summary>完整抓取後建不出基準的原因（<see cref="UploadBaseline.MissReason"/>）。</summary>
public enum BaselineMiss
{
    None,
    HistoryFailed,
    NoUploadTime,
    HistoryTruncated,
}

/// <summary>背景更新的一件道具為什麼沒有先問、直接完整抓取。</summary>
public enum PrecheckSkip
{
    None,
    NoBaseline,
    Mismatch,
    Stale,
    SaleWindow,

    /// <summary>本場先問過一次、回應沒有這個世界的時間。</summary>
    NoTime,
}

/// <summary>先問之後一件道具的去向。</summary>
public enum PrecheckOutcome
{
    Unchanged,
    Changed,
    MissingTime,
    SaleWindow,
}

public static class UploadTimePrecheck
{
    /// <summary>aggregated 與 CurrentlyShown 的上傳時間來自不同查詢，實測差距在幾秒內。</summary>
    public const long ToleranceMs = 60_000;

    /// <summary>快取 CSV 的 LastUpdate 只存到秒。</summary>
    public static readonly TimeSpan StampTolerance = TimeSpan.FromSeconds(2);

    /// <summary>距上次完整抓取超過這麼久就不先問，讓每件道具至少這麼久完整抓一次（刪單不改上傳時間）。</summary>
    public static readonly TimeSpan MaxBaselineAge = TimeSpan.FromDays(7);

    public static PrecheckSkip Eligibility(UploadBaseline? baseline, DateTime cachedLastUpdate, DateTime now, int windowDays)
    {
        if (baseline == null)
        {
            return PrecheckSkip.NoBaseline;
        }

        if (baseline.WindowDays != windowDays
            || Math.Abs(baseline.StampTicks - cachedLastUpdate.Ticks) > StampTolerance.Ticks)
        {
            return PrecheckSkip.Mismatch;
        }

        if (IsStale(baseline, now))
        {
            return PrecheckSkip.Stale;
        }

        return baseline.SaleCountAt(now) == null ? PrecheckSkip.SaleWindow : PrecheckSkip.None;
    }

    public static bool IsStale(UploadBaseline baseline, DateTime now)
    {
        var ageMs = new DateTimeOffset(now).ToUnixTimeMilliseconds() - baseline.FetchedAtUnixMs;
        return ageMs > (long)MaxBaselineAge.TotalMilliseconds || ageMs < -(long)MaxBaselineAge.TotalMilliseconds;
    }

    /// <param name="aggregatedTimeMs">aggregated 回應裡這個世界的上傳時間；回應沒列這件或沒列這個世界時傳 null。</param>
    /// <param name="saleCount">結果為 <see cref="PrecheckOutcome.Unchanged"/> 時的此刻 N 日成交數。</param>
    public static PrecheckOutcome Decide(UploadBaseline baseline, long? aggregatedTimeMs, DateTime now, out int saleCount)
    {
        saleCount = 0;
        if (aggregatedTimeMs is not > 0)
        {
            return PrecheckOutcome.MissingTime;
        }

        if (Math.Abs(aggregatedTimeMs.Value - baseline.UploadTimeMs) > ToleranceMs)
        {
            return PrecheckOutcome.Changed;
        }

        var count = baseline.SaleCountAt(now);
        if (count == null)
        {
            return PrecheckOutcome.SaleWindow;
        }

        saleCount = count.Value;
        return PrecheckOutcome.Unchanged;
    }
}

/// <summary>
/// 先問上傳時間的請求額度。以改前做法為基準記帳：一批 n 件改前至少要 2n/滿批 次請求；
/// 先問要 1 次，加上要重抓的 r 件最多 2·⌈r/滿批⌉ 次。額度 ≥1 才准先問，所以整場最多比改前多 1 次（第一次試探），
/// 再加 <see cref="FreeLearningRequests"/> 次回應沒有時間的學習成本。
/// 非執行緒安全，只給查價佇列（並行度 1）用。
/// </summary>
public sealed class PrecheckBudget
{
    /// <summary>
    /// 回應沒有時間的（道具, 世界）本場只會被先問一次（之後記進 <see cref="PrecheckExclusions"/>），
    /// 那一次先問請求裡它們分攤的部分整場最多免記這麼多次；用完照常記帳。
    /// </summary>
    public const double FreeLearningRequests = 4;

    public double Credit { get; private set; } = 1;

    public double FreeLearningLeft { get; private set; } = FreeLearningRequests;

    public bool CanAttempt => Credit >= 1;

    public void RecordFailure()
    {
        Credit -= 1;
    }

    /// <param name="items">這組總件數（先問的＋不先問的）。</param>
    /// <param name="refetched">要完整抓取的件數（含回應沒有時間的）。</param>
    /// <param name="fullBatch">完整抓取一批的上限。</param>
    /// <param name="candidates">先問的件數。</param>
    /// <param name="noTime">先問的件數裡回應沒有時間的：當作本來就不先問，先問那 1 次請求只由其餘的分攤。</param>
    public void RecordResult(int items, int refetched, int fullBatch, int candidates, int noTime)
    {
        var share = candidates <= 0 ? 0 : Math.Clamp((double)noTime / candidates, 0, 1);
        var free = Math.Min(share, FreeLearningLeft);
        FreeLearningLeft -= free;
        var precheckCost = 1 - free;
        if (candidates > 0 && noTime >= candidates)
        {
            // 整批都沒有時間：要重抓的正是改前本來就要抓的，多花的只有先問那 1 次。
            Credit -= precheckCost;
            return;
        }

        var baseline = 2.0 * items / fullBatch;
        var spent = precheckCost + 2 * ((refetched + fullBatch - 1) / fullBatch);
        Credit += baseline - spent;
    }
}

/// <summary>
/// 本場不再先問的（道具, 世界）與原因：對方認不得（照改前歸在「沒有基準」）或回應沒有時間。
/// 只增不減，重新載入插件才清空。執行緒安全。
/// </summary>
public sealed class PrecheckExclusions
{
    private readonly ConcurrentDictionary<(uint ItemId, uint WorldId), PrecheckSkip> _entries = new();

    public int Count => _entries.Count;

    public void MarkUnsupported(uint itemId, uint worldId)
    {
        _entries[(itemId, worldId)] = PrecheckSkip.NoBaseline;
    }

    /// <summary>已因認不得而排除的不改原因。</summary>
    public void MarkNoTime(uint itemId, uint worldId)
    {
        _entries.TryAdd((itemId, worldId), PrecheckSkip.NoTime);
    }

    public bool TryGet(uint itemId, uint worldId, out PrecheckSkip reason)
    {
        return _entries.TryGetValue((itemId, worldId), out reason);
    }
}

/// <summary>
/// 基準的存放處＋附屬檔讀寫。檔案獨立於 market_cache.csv（那份格式不動，舊版照樣讀得回）。
/// 讀寫呼叫端負責不在框架執行緒、不在鎖內呼叫。
/// </summary>
public sealed class UploadBaselineStore
{
    public const string FileHeader = "AllaganTools market upload baseline v1";

    private readonly ConcurrentDictionary<(uint ItemId, uint WorldId), UploadBaseline> _entries = new();
    private int _dirty;

    public int Count => _entries.Count;

    public bool TryGet(uint itemId, uint worldId, out UploadBaseline? baseline)
    {
        var ok = _entries.TryGetValue((itemId, worldId), out var b);
        baseline = b;
        return ok;
    }

    public void Set(uint itemId, uint worldId, UploadBaseline baseline)
    {
        _entries[(itemId, worldId)] = baseline;
        Volatile.Write(ref _dirty, 1);
    }

    public void Remove(uint itemId, uint worldId)
    {
        if (_entries.TryRemove((itemId, worldId), out _))
        {
            Volatile.Write(ref _dirty, 1);
        }
    }

    public string Serialize()
    {
        var sb = new StringBuilder(_entries.Count * 64);
        sb.Append(FileHeader).Append('\n');
        foreach (var ((itemId, worldId), b) in _entries)
        {
            sb.Append(itemId.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(worldId.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(b.UploadTimeMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(b.FetchedAtUnixMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(b.StampTicks.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(b.WindowDays.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(b.SaleTotal.ToString(CultureInfo.InvariantCulture)).Append(',');
            for (var i = 0; i < b.OldestSales.Length; i++)
            {
                if (i != 0)
                {
                    sb.Append(' ');
                }

                sb.Append(b.OldestSales[i].ToString(CultureInfo.InvariantCulture));
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>整份解析；任何一行不合格式就擲 <see cref="FormatException"/>（呼叫端把整個檔當壞檔）。</summary>
    public static List<((uint ItemId, uint WorldId) Key, UploadBaseline Baseline)> Parse(string text)
    {
        var result = new List<((uint, uint), UploadBaseline)>();
        var lines = text.Replace("\r", string.Empty).Split('\n');
        if (lines.Length == 0 || lines[0] != FileHeader)
        {
            throw new FormatException("檔頭不符");
        }

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
            {
                continue;
            }

            var f = line.Split(',');
            if (f.Length != 8)
            {
                throw new FormatException($"第 {i + 1} 行欄位數 {f.Length}");
            }

            var sales = f[7].Length == 0
                ? Array.Empty<int>()
                : Array.ConvertAll(f[7].Split(' '), s => int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture));
            var total = int.Parse(f[6], NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (sales.Length > UploadBaseline.MaxStoredSales || total < sales.Length)
            {
                throw new FormatException($"第 {i + 1} 行成交筆數不合理");
            }

            var key = (uint.Parse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture),
                uint.Parse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture));
            result.Add((key, new UploadBaseline(
                long.Parse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture),
                long.Parse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture),
                long.Parse(f[4], NumberStyles.Integer, CultureInfo.InvariantCulture),
                int.Parse(f[5], NumberStyles.Integer, CultureInfo.InvariantCulture),
                total, sales)));
        }

        return result;
    }

    public enum LoadStatus
    {
        Missing,
        Loaded,
        Corrupt,
    }

    /// <summary>
    /// 讀檔併入（本場已經有的鍵不覆蓋）。過舊的捨棄。讀不了或格式不對：檔案改名成 .bad、從空白開始，不擲出去。
    /// </summary>
    public LoadStatus Load(string path, DateTime now, out int loaded, out int stale, out Exception? error)
    {
        loaded = 0;
        stale = 0;
        error = null;
        try
        {
            if (!File.Exists(path))
            {
                return LoadStatus.Missing;
            }

            var parsed = Parse(File.ReadAllText(path, Encoding.UTF8));
            foreach (var (key, baseline) in parsed)
            {
                if (UploadTimePrecheck.IsStale(baseline, now))
                {
                    stale++;
                    continue;
                }

                if (_entries.TryAdd(key, baseline))
                {
                    loaded++;
                }
            }

            return LoadStatus.Loaded;
        }
        catch (Exception ex)
        {
            error = ex;
            try
            {
                File.Move(path, path + ".bad", true);
            }
            catch (Exception)
            {
                // 刻意不處理：改名失敗下次存檔會整份覆寫掉壞檔。
            }

            return LoadStatus.Corrupt;
        }
    }

    /// <summary>有變動才寫。先寫暫存檔、讀回驗過筆數再取代正式檔；失敗回例外、正式檔不動。</summary>
    public Exception? SaveIfDirty(string path)
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0)
        {
            return null;
        }

        var tempPath = path + ".tmp";
        try
        {
            var text = Serialize();
            File.WriteAllText(tempPath, text, new UTF8Encoding(false));
            var expected = text.Split('\n').Length - 2;
            var readBack = Parse(File.ReadAllText(tempPath, Encoding.UTF8)).Count;
            if (readBack != expected)
            {
                throw new IOException($"暫存檔讀回 {readBack} 筆，應為 {expected} 筆");
            }

            File.Move(tempPath, path, true);
            return null;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _dirty, 1);
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception)
            {
                // 刻意不處理：刪不掉的暫存檔下一次寫入會覆寫。
            }

            return ex;
        }
    }
}
