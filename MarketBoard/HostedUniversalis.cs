using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AllaganLib.Shared.Interfaces;
using AllaganLib.Shared.Services;
using CriticalCommonLib.Helpers;
using CriticalCommonLib.Interfaces;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace CriticalCommonLib.MarketBoard;

public class HostedUniversalis : BackgroundService, IUniversalis
{
    private readonly UniversalisUserAgent _userAgent;
    private readonly ExcelSheet<World> _worldSheet;
    private readonly IFramework _framework;
    private readonly IHostedUniversalisConfiguration _hostedUniversalisConfiguration;
    private readonly UniversalisAvailability _universalisAvailability;
    private readonly MarketableItemFilter _marketable;
    private readonly ConcurrentDictionary<uint, byte> _notFoundLoggedWorlds = new();

    /// <summary>
    /// 已經吼過「請求形狀不對」的(世界 id, HTTP 狀態碼)。這一類重試不會變好,所以每種
    /// 只寫一次 Error,不進退避迴圈。
    /// </summary>
    private readonly ConcurrentDictionary<(uint, int), byte> _badRequestLoggedWorlds = new();

    /// <summary>
    /// 已經寫過「第一次查價成功」的世界。讓使用者在 log 裡看得到「有成功」,不只看得到失敗。
    /// </summary>
    private readonly ConcurrentDictionary<uint, byte> _successLoggedWorlds = new();

    /// <summary>
    /// 第一次與恢復之外的成功只累計，每 <see cref="SuccessSummaryInterval"/> 寫一行彙總（卸載時把剩下的寫掉）。
    /// 鎖只護這兩個欄位；鎖內只組字串，寫 log 在鎖外。
    /// </summary>
    private readonly object _successTallyLock = new();
    private readonly Dictionary<string, (int Batches, int Items)> _successTally = new();
    private long _successTallyStartTicks;
    private static readonly TimeSpan SuccessSummaryInterval = TimeSpan.FromMinutes(10);

    /// <summary>彙總行的來源與批次分佈。同受 <see cref="_successTallyLock"/> 保護。</summary>
    private int _tallyBackgroundItems;
    private int _tallyInterfaceItems;
    private int _tallyBackgroundBatches;
    private int _tallyInterfaceBatches;
    private int _tallyMixedBatches;
    private readonly int[] _tallySizeBuckets = new int[4];

    /// <summary>背景更新的上傳時間比對（沒變／有變／沒有值＝回應沒時間＋本次載入首次查到）。同受 <see cref="_successTallyLock"/> 保護。</summary>
    private int _tallyUploadUnchanged;
    private int _tallyUploadChanged;
    private int _tallyUploadMissing;
    private int _tallyUploadNoBaseline;

    /// <summary>上面四項之中，CurrentlyShown 沒給時間、改用成交紀錄回應時間的筆數。同受 <see cref="_successTallyLock"/> 保護。</summary>
    private int _tallyUploadFromHistory;

    /// <summary>介面與背景查到的上傳時間都記；只有背景更新的比對結果進彙總。</summary>
    private readonly UploadTimeTracker _uploadTimes = new();

    /// <summary>送出的 HTTP 請求數（含失敗），每次彙總時歸零。</summary>
    private int _requestsSent;

    /// <summary>背景更新先問上傳時間的比較基準；存在 <see cref="_baselinePath"/>，載入完成前不先問、也不存檔。</summary>
    private readonly UploadBaselineStore _baselines = new();
    private readonly string _baselinePath;
    private volatile bool _baselinesLoaded;
    private int _baselineSaving;
    private long _baselineLastSaveTicks;
    private int _baselineSaveFailureLogged;
    private static readonly TimeSpan BaselineSaveInterval = TimeSpan.FromMinutes(2);

    /// <summary>只在查價佇列（並行度 1）上讀寫。</summary>
    private readonly PrecheckBudget _precheckBudget = new();
    private int _precheckBudgetLogged;

    /// <summary>一次先問的上限（aggregated 端點一次最多 100 件）。湊不滿 <see cref="MinPrecheckBatch"/> 件的直接完整抓取：先問那一次請求划不來。</summary>
    private const int PrecheckBatchSize = 100;
    private const int MinPrecheckBatch = UniversalisBatchSizing.MaxBatchSize;
    private readonly PrecheckCooldown _precheckCooldown = new();
    private readonly PrecheckFailureStreak _precheckFailureStreak = new();

    private readonly PrecheckExclusions _precheckExcluded = new();

    /// <summary>TCToolbox 共用的 Universalis 狀態；TCToolbox 不在時每個呼叫都是空操作。</summary>
    private readonly TcUniversalisHubClient _hub;
    private int _hubPublished, _sharedPauseDeferred;
    private long _sharedPauseLoggedUntil;

    /// <summary>
    /// 一個世界這一波背景更新的暫存。先問的與不先問的放在一起，最後要完整抓取的合成一組送出：
    /// 分開送會把同一波拆成更多零頭批次，反而比改前多送請求。
    /// </summary>
    private sealed class PrecheckGroup
    {
        public DateTime Due;

        /// <summary>要先問的道具（值＝排入時快取那筆的 LastUpdate）。</summary>
        public readonly Dictionary<uint, DateTime> Candidates = new();

        /// <summary>不先問、直接完整抓取的道具。</summary>
        public readonly List<uint> Direct = new();
    }

    /// <summary>受 <see cref="_precheckLock"/> 保護；鎖內不做 I/O、不排工作。</summary>
    private readonly object _precheckLock = new();
    private readonly Dictionary<uint, PrecheckGroup> _precheckPending = new();
    private long _precheckEarliestDueTicks = long.MaxValue;
    private readonly List<(uint WorldId, PrecheckGroup Group)> _precheckDue = new();

    /// <summary>先問的彙總計數，全部走 Interlocked，彙總時歸零。</summary>
    private int _pcBatches, _pcItems, _pcUnchanged, _pcChanged, _pcFailed, _pcMissing, _pcWindow, _pcRateLimited;
    private int _skipNoBaseline, _skipMismatch, _skipStale, _skipWindow, _skipThrottled, _skipSmall, _skipNoTime;

    /// <summary>HTTP 429 之後等多久再送（完整抓取與先問相同）。</summary>
    private static readonly TimeSpan RateLimitWait = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 收到 429 起到這個時刻（DateTime.Ticks）為止，所有世界都不送新請求、先記著到時再送。
    /// 重試改成不佔佇列之後，佇列不再因等待而停住；這個暫停保住「被限流就整體慢下來」。
    /// </summary>
    private long _rateLimitedUntilTicks;

    private DateTime MarkRateLimited()
    {
        var until = DateTime.Now + RateLimitWait;
        long current;
        do
        {
            current = Interlocked.Read(ref _rateLimitedUntilTicks);
            if (current >= until.Ticks)
            {
                return new DateTime(current, DateTimeKind.Local);
            }
        }
        while (Interlocked.CompareExchange(ref _rateLimitedUntilTicks, until.Ticks, current) != current);

        return until;
    }

    private bool InRateLimitPause(out DateTime until)
    {
        var ticks = Interlocked.Read(ref _rateLimitedUntilTicks);
        until = new DateTime(ticks, DateTimeKind.Local);
        return ticks > DateTime.Now.Ticks;
    }

    /// <summary>先問回應沒有時間的件數依世界名稱分；彙總時取走。</summary>
    private readonly ConcurrentDictionary<string, int> _pcMissingByWorld = new();

    /// <summary>由背景定時更新排入、還沒查成功的（道具, 世界）。用於彙總分來源，以及 TCToolbox 共用暫停只擋背景更新。</summary>
    private readonly ConcurrentDictionary<(uint, uint), byte> _backgroundKeys = new();

    /// <summary>
    /// 每個世界目前連續失敗幾次。成功一次就清掉,清掉的時候寫一則「已恢復」。
    /// </summary>
    private readonly ConcurrentDictionary<uint, int> _worldFailureStreak = new();

    /// <summary>
    /// 每個世界的暫時性失敗統計（含先問）。退避中這個世界不送請求，要查的道具記進 <see cref="_deferred"/>，退避結束再整批送。
    /// 批次大小不因失敗而變小：拆小批＝同樣件數要更多請求，對方越不穩送得越多。
    /// </summary>
    private readonly ConcurrentDictionary<uint, UniversalisFailureWindow> _failureWindows = new();

    /// <summary>退避中暫存的道具。受 <see cref="_deferLock"/> 保護；鎖內不做 I/O、不排工作。</summary>
    private sealed class DeferredWorld
    {
        public DateTime Due;

        /// <summary>介面觸發的完整抓取；放回時照介面送（不受 TCToolbox 共用暫停約束）。</summary>
        public readonly HashSet<uint> Direct = new();

        /// <summary>背景更新的完整抓取；放回時照背景送。同一件同時在 <see cref="Direct"/> 時以介面為準。</summary>
        public readonly HashSet<uint> BackgroundDirect = new();

        /// <summary>先問的候選（值＝排入時快取那筆的 LastUpdate）；退避結束照背景更新重排，仍可先問。</summary>
        public readonly Dictionary<uint, DateTime> Candidates = new();
    }

    private readonly object _deferLock = new();
    private readonly Dictionary<uint, DeferredWorld> _deferred = new();
    private long _deferredEarliestDueTicks = long.MaxValue;
    private readonly List<(uint WorldId, DeferredWorld Items)> _deferredDue = new();

    /// <summary>
    /// 先問之後要完整抓取的背景道具，依世界暫存：湊滿一批就送；該世界沒有排著或在跑的先問、或暫存滿 <see cref="RefetchMaxWait"/> 才把零頭交給一般佇列。
    /// 受 <see cref="_refetchLock"/> 保護（鎖順序：<see cref="_refetchLock"/> 先於 <see cref="_precheckLock"/>）。介面查價不經這裡。
    /// </summary>
    private sealed class RefetchStage
    {
        public DateTime FirstAdded;
        public readonly HashSet<uint> Items = new();
    }

    private static readonly TimeSpan RefetchMaxWait = TimeSpan.FromSeconds(60);
    private readonly object _refetchLock = new();
    private readonly Dictionary<uint, RefetchStage> _refetchStaging = new();
    private int _refetchStagedWorlds;
    private readonly List<(uint WorldId, HashSet<uint> Items)> _refetchDue = new();

    /// <summary>已排進佇列、還沒把結果交回框架執行緒的先問批數。受 <see cref="_precheckLock"/> 保護。</summary>
    private readonly Dictionary<uint, int> _precheckOutstanding = new();

    /// <summary>
    /// 零星失敗與 429 的重試：記到期時間，到期才排回佇列（不在並行度 1 的佇列裡等，免得擋住別的世界與介面查價）。
    /// 受 <see cref="_retryLock"/> 保護；等待期間仍計入 <see cref="QueuedCount"/>。
    /// </summary>
    private readonly object _retryLock = new();
    private readonly List<(uint WorldId, List<uint> Items, uint Attempt, DateTime Due)> _retries = new();
    private long _retryEarliestDueTicks = long.MaxValue;
    private readonly List<(uint WorldId, List<uint> Items, uint Attempt, DateTime Due)> _retriesDue = new();

    /// <summary>
    /// 一次最多查幾筆。
    /// </summary>
    private const int MaxBatchSize = UniversalisBatchSizing.MaxBatchSize;

    /// <summary>
    /// 回應內容（解壓後）上限。正常一批遠小於 1 MB，接近這個量的不會是價格資料；
    /// 超過時 GetAsync 擲 <see cref="HttpRequestError.ConfigurationLimitExceeded"/>，各呼叫端放棄該次回應、不重試。
    /// </summary>
    private const long MaxResponseBytes = 8 * 1024 * 1024;

    /// <summary>
    /// 目前是否還有任何世界查得到 universalis 資料。判定細節在 UniversalisAvailability:
    /// 依據 universalis 自己的世界清單逐個世界判定,不按客戶端語言一刀切。
    /// </summary>
    public bool MarketApiAvailable => _universalisAvailability.MarketDataAvailable;

    public ILogger<HostedUniversalis> Logger { get; }
    public HttpClient HttpClient { get; }
    public BackgroundTaskQueue UniversalisQueue { get; }
    private Dictionary<uint, string> _worldNames = new();
    public uint QueueTime { get; } = 5;

    /// <summary>同一批道具在佇列內最多重試幾次（429 等待與零星失敗的退避重試都算）；退避期間暫存再送的不算。</summary>
    public uint MaxRetries { get; } = 5;

    /// <summary>
    /// <see cref="LastFailure"/> 的存放處,存 Ticks + 1 ——
    /// DateTime.MinValue.Ticks 就是 0,會和「還沒失敗過」的哨兵值撞在一起。
    /// </summary>
    private long _lastFailureTicks;

    /// <summary>
    /// 最近一次查價失敗的時間;null = 沒失敗過,或已經成功而被清掉。
    /// 🔴 背景查價工作寫、ImGui 繪製執行緒讀,兩邊都不拿鎖 ⇒ DateTime? 的
    ///    16 bytes 指派不是原子的,會讀到半套。
    /// </summary>
    public DateTime? LastFailure
    {
        get
        {
            var ticks = Volatile.Read(ref _lastFailureTicks);
            return ticks == 0 ? null : new DateTime(ticks - 1, DateTimeKind.Local);
        }
        private set => Volatile.Write(ref _lastFailureTicks,
            value is null ? 0L : value.Value.Ticks + 1);
    }

    private int _tooManyRequestsFlag;

    /// <summary>
    /// 讀寫兩端同 <see cref="LastFailure"/>。bool 不會撕裂,但沒有屏障會一直讀到舊值。
    /// </summary>
    public bool TooManyRequests
    {
        get => Volatile.Read(ref _tooManyRequestsFlag) != 0;
        private set => Volatile.Write(ref _tooManyRequestsFlag, value ? 1 : 0);
    }

    /// <summary>寫入端走 Interlocked,這裡只需要一道讀取屏障。</summary>
    public int QueuedCount => Volatile.Read(ref _queuedCount);


    public HostedUniversalis(ILogger<HostedUniversalis> logger, UniversalisUserAgent userAgent, HttpClient httpClient, BackgroundTaskQueue.Factory taskQueueFactory, ExcelSheet<World> worldSheet, IFramework framework, IHostedUniversalisConfiguration hostedUniversalisConfiguration, UniversalisAvailability universalisAvailability, ExcelSheet<Item> itemSheet, IDalamudPluginInterface pluginInterface)
    {
        _baselinePath = Path.Join(pluginInterface.ConfigDirectory.FullName, "market_upload_baseline.csv");
        _userAgent = userAgent;
        _worldSheet = worldSheet;
        _framework = framework;
        _hostedUniversalisConfiguration = hostedUniversalisConfiguration;
        _universalisAvailability = universalisAvailability;
        _marketable = new MarketableItemFilter(id =>
            itemSheet.GetRowOrDefault(id) is { } row ? (row.IsUntradable, row.ItemSearchCategory.RowId) : null);
        Logger = logger;
        _hub = TcUniversalisHubClient.Create(pluginInterface, "InventoryTools", msg => logger.LogInformation("{HubMessage}", msg));
        HttpClient = httpClient;
        httpClient.DefaultRequestHeaders.Add("User-Agent", $"AllaganTools/{_userAgent.PluginVersion}");
        if (httpClient.MaxResponseContentBufferSize > MaxResponseBytes)
        {
            // 已送過請求的 HttpClient 不能再改上限；寧可不設也不讓建構失敗、整個插件載入不起來。
            try
            {
                httpClient.MaxResponseContentBufferSize = MaxResponseBytes;
            }
            catch (InvalidOperationException)
            {
                logger.LogWarning("universalis 用的連線已經送過請求，無法設定回應大小上限；這次不限制回應大小，其餘照常。");
            }
        }
        UniversalisQueue = taskQueueFactory.Invoke("Universalis Queue", 1);
        _framework.Update += FrameworkOnUpdate;
    }

    private void FrameworkOnUpdate(IFramework framework)
    {
        var worlds = _queueEnumerator.Begin(_queueWorldItemIds);
        while (worlds.MoveNext())
        {
            var world = worlds.Current;
            if (world.Value.Item1 < DateTime.Now)
            {
                QueueDueWorld(world.Key);
                break;
            }
        }

        if (Volatile.Read(ref _precheckEarliestDueTicks) <= DateTime.Now.Ticks)
        {
            FlushDuePrechecks();
        }

        if (Volatile.Read(ref _deferredEarliestDueTicks) <= DateTime.Now.Ticks)
        {
            ReleaseDueDeferred();
        }

        if (Volatile.Read(ref _retryEarliestDueTicks) <= DateTime.Now.Ticks)
        {
            DispatchDueRetries();
        }

        if (Volatile.Read(ref _refetchStagedWorlds) > 0)
        {
            FlushStagedRefetch();
        }
    }

    /// <summary>
    /// 呼叫端已把 <paramref name="direct"/>／<paramref name="candidates"/> 從佇列計數扣掉。同一件同時在兩邊時只留完整抓取。
    /// </summary>
    /// <param name="directBackground">完整抓取那些的來源：true＝背景更新、false＝介面、null＝逐件看 <see cref="_backgroundKeys"/>。</param>
    private void Defer(uint worldId, DateTime due, IEnumerable<uint>? direct, IReadOnlyDictionary<uint, DateTime>? candidates,
        bool? directBackground)
    {
        lock (_deferLock)
        {
            if (!_deferred.TryGetValue(worldId, out var entry))
            {
                entry = new DeferredWorld { Due = due };
                _deferred[worldId] = entry;
            }
            else if (due > entry.Due)
            {
                entry.Due = due;
            }

            if (direct != null)
            {
                foreach (var itemId in direct)
                {
                    entry.Candidates.Remove(itemId);
                    if (directBackground ?? _backgroundKeys.ContainsKey((itemId, worldId)))
                    {
                        if (!entry.Direct.Contains(itemId))
                        {
                            entry.BackgroundDirect.Add(itemId);
                        }
                    }
                    else
                    {
                        entry.BackgroundDirect.Remove(itemId);
                        entry.Direct.Add(itemId);
                    }
                }
            }

            if (candidates != null)
            {
                foreach (var (itemId, lastUpdate) in candidates)
                {
                    if (!entry.Direct.Contains(itemId) && !entry.BackgroundDirect.Contains(itemId))
                    {
                        entry.Candidates[itemId] = lastUpdate;
                    }
                }
            }

            RecomputeDeferredDue();
        }
    }

    /// <summary>呼叫端持有 <see cref="_deferLock"/>。</summary>
    private void RecomputeDeferredDue()
    {
        var earliest = long.MaxValue;
        foreach (var entry in _deferred.Values)
        {
            earliest = Math.Min(earliest, entry.Due.Ticks);
        }

        Volatile.Write(ref _deferredEarliestDueTicks, earliest);
    }

    /// <summary>框架執行緒。退避到期的世界：完整抓取的照記下的來源（介面／背景）重排、先問候選照背景更新重排。</summary>
    private void ReleaseDueDeferred()
    {
        var now = DateTime.Now;
        _deferredDue.Clear();
        lock (_deferLock)
        {
            foreach (var (worldId, entry) in _deferred)
            {
                if (entry.Due <= now)
                {
                    _deferredDue.Add((worldId, entry));
                }
            }

            foreach (var due in _deferredDue)
            {
                _deferred.Remove(due.WorldId);
            }

            RecomputeDeferredDue();
        }

        foreach (var (worldId, entry) in _deferredDue)
        {
            var direct = entry.Direct.Count + entry.BackgroundDirect.Count;
            Logger.LogInformation(
                "universalis 對世界「{WorldName}」的暫停結束,補送暫停期間記下的 {Count} 件(完整抓取 {Direct}、先問候選 {Candidates})。",
                WorldLabelForFramework(worldId), direct + entry.Candidates.Count, direct,
                entry.Candidates.Count);
            foreach (var itemId in entry.Direct)
            {
                QueuePriceCheck(itemId, worldId, false);
            }

            foreach (var itemId in entry.BackgroundDirect)
            {
                QueuePriceCheck(itemId, worldId, true);
            }

            foreach (var (itemId, lastUpdate) in entry.Candidates)
            {
                QueueBackgroundRefresh(itemId, worldId, lastUpdate);
            }
        }

        _deferredDue.Clear();
    }

    /// <summary>查價佇列上呼叫。這批不釋放佇列計數，到期排回時也不再加。</summary>
    private void ScheduleRetry(List<uint> itemIds, uint worldId, uint attempt, DateTime due)
    {
        lock (_retryLock)
        {
            _retries.Add((worldId, itemIds, attempt, due));
            RecomputeRetryDue();
        }
    }

    /// <summary>呼叫端持有 <see cref="_retryLock"/>。</summary>
    private void RecomputeRetryDue()
    {
        var earliest = long.MaxValue;
        foreach (var retry in _retries)
        {
            earliest = Math.Min(earliest, retry.Due.Ticks);
        }

        Volatile.Write(ref _retryEarliestDueTicks, earliest);
    }

    /// <summary>框架執行緒。</summary>
    private void DispatchDueRetries()
    {
        var now = DateTime.Now;
        _retriesDue.Clear();
        lock (_retryLock)
        {
            for (var i = _retries.Count - 1; i >= 0; i--)
            {
                if (_retries[i].Due <= now)
                {
                    _retriesDue.Add(_retries[i]);
                    _retries.RemoveAt(i);
                }
            }

            RecomputeRetryDue();
        }

        foreach (var (worldId, items, attempt, _) in _retriesDue)
        {
            UniversalisQueue.QueueBackgroundWorkItemAsync(token => RetrieveMarketBoardPrices(items, worldId, token, attempt));
        }

        _retriesDue.Clear();
    }

    /// <summary>呼叫端持有 <see cref="_precheckLock"/>：先問那組從暫存移出、要排進佇列的那一刻記上。</summary>
    private void MarkPrecheckOutstanding(uint worldId)
    {
        _precheckOutstanding.TryGetValue(worldId, out var n);
        _precheckOutstanding[worldId] = n + 1;
    }

    private void PrecheckDone(uint worldId)
    {
        lock (_precheckLock)
        {
            if (_precheckOutstanding.TryGetValue(worldId, out var n))
            {
                if (n <= 1)
                {
                    _precheckOutstanding.Remove(worldId);
                }
                else
                {
                    _precheckOutstanding[worldId] = n - 1;
                }
            }
        }
    }

    private bool HasPendingPrecheck(uint worldId)
    {
        lock (_precheckLock)
        {
            return _precheckPending.ContainsKey(worldId) || _precheckOutstanding.ContainsKey(worldId);
        }
    }

    /// <summary>先問之後要完整抓取的背景道具：湊滿整批的直接送，零頭留著等 <see cref="FlushStagedRefetch"/>。</summary>
    private void StageRefetch(List<uint> refetch, uint worldId)
    {
        if (refetch.Count == 0)
        {
            return;
        }

        List<HashSet<uint>>? full = null;
        lock (_refetchLock)
        {
            if (!_refetchStaging.TryGetValue(worldId, out var stage))
            {
                stage = new RefetchStage { FirstAdded = DateTime.Now };
                _refetchStaging[worldId] = stage;
            }

            foreach (var itemId in refetch)
            {
                stage.Items.Add(itemId);
            }

            while (stage.Items.Count >= MaxBatchSize)
            {
                var batch = new HashSet<uint>(stage.Items.Take(MaxBatchSize));
                stage.Items.ExceptWith(batch);
                full ??= new List<HashSet<uint>>();
                full.Add(batch);
            }

            if (stage.Items.Count == 0)
            {
                _refetchStaging.Remove(worldId);
            }

            Volatile.Write(ref _refetchStagedWorlds, _refetchStaging.Count);
        }

        if (full == null)
        {
            return;
        }

        foreach (var batch in full)
        {
            foreach (var itemId in batch)
            {
                _backgroundKeys[(itemId, worldId)] = default;
            }

            SendQueuedBatch(batch, worldId);
        }
    }

    /// <summary>框架執行緒。零頭交給一般佇列（和同世界其他待送的併批，5 秒後送）。</summary>
    private void FlushStagedRefetch()
    {
        var now = DateTime.Now;
        _refetchDue.Clear();
        lock (_refetchLock)
        {
            foreach (var (worldId, stage) in _refetchStaging)
            {
                if (now - stage.FirstAdded >= RefetchMaxWait || !HasPendingPrecheck(worldId))
                {
                    _refetchDue.Add((worldId, stage.Items));
                }
            }

            foreach (var due in _refetchDue)
            {
                _refetchStaging.Remove(due.WorldId);
            }

            Volatile.Write(ref _refetchStagedWorlds, _refetchStaging.Count);
        }

        foreach (var (worldId, items) in _refetchDue)
        {
            foreach (var itemId in items)
            {
                QueuePriceCheck(itemId, worldId, true);
            }
        }

        _refetchDue.Clear();
    }

    /// <summary>框架執行緒用：不寫進 <see cref="_worldNames"/>（那份只在查價佇列上讀寫）。</summary>
    private string WorldLabelForFramework(uint worldId)
    {
        var world = _worldSheet.GetRowOrDefault(worldId);
        return world == null ? worldId.ToString(CultureInfo.InvariantCulture) : world.Value.Name.ExtractText();
    }

    /// <summary>
    /// 查價佇列上呼叫，只給背景更新用：TCToolbox 回報 Universalis 不穩時回 true 並給出暫停結束時間（≤ 10 分鐘），
    /// 呼叫端照「整個世界暫停」記下來、到期再送。介面觸發的查價不看它。
    /// </summary>
    private bool InSharedPause(uint worldId, int count, out DateTime until)
    {
        until = default;
        var ms = _hub.PausedUntilMs();
        if (ms == 0)
        {
            return false;
        }

        until = DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;
        Interlocked.Add(ref _sharedPauseDeferred, count);
        if (Interlocked.Exchange(ref _sharedPauseLoggedUntil, ms) != ms)
        {
            Logger.LogInformation(
                "TCToolbox 回報 universalis 不穩,背景更新暫停到 {Until:HH:mm:ss}(世界「{WorldName}」這批 {Count} 件先記著,到時再送);介面上手動查價照常。",
                until, WorldLabel(worldId), count);
        }

        return true;
    }

    private bool AllBackground(List<uint> itemIds, uint worldId)
    {
        foreach (var itemId in itemIds)
        {
            if (!_backgroundKeys.ContainsKey((itemId, worldId)))
            {
                return false;
            }
        }

        return true;
    }

    private void ReportHubFailure(HttpStatusCode? statusCode, int retryAfterSec = 0)
        => _hub.Report(statusCode == HttpStatusCode.TooManyRequests
            ? TcUniversalisHubClient.OutcomeRateLimited
            : TcUniversalisHubClient.OutcomeTransient, retryAfterSec);

    /// <summary>每個世界最多每 <see cref="HubSuccessInterval"/> 回報一次成功（TCToolbox 只有成功回報會解除暫停、把加倍歸零）。</summary>
    private void ReportHubSuccess(uint worldId)
    {
        var now = Environment.TickCount64;
        var last = _hubSuccessReportedAt.GetOrAdd(worldId, long.MinValue / 2);
        if (now - last < (long)HubSuccessInterval.TotalMilliseconds
            || !_hubSuccessReportedAt.TryUpdate(worldId, now, last))
        {
            return;
        }

        _hub.Report(TcUniversalisHubClient.OutcomeSuccess, 0);
    }

    private static readonly TimeSpan HubSuccessInterval = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<uint, long> _hubSuccessReportedAt = new();

    /// <summary>回應的 Retry-After（秒，0～600）；沒給或讀不懂回 0（對方退回自己的預設）。</summary>
    private static int RetryAfterSeconds(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        TimeSpan? delta = retryAfter?.Delta;
        if (delta == null && retryAfter?.Date is { } date)
        {
            delta = date - DateTimeOffset.UtcNow;
        }

        return delta is { } d ? (int)Math.Clamp(Math.Ceiling(d.TotalSeconds), 0, 600) : 0;
    }

    /// <summary>查價佇列上呼叫。這個世界退避中時回 true 並給出結束時間。</summary>
    private bool InWorldBackoff(uint worldId, DateTime now, out DateTime until)
    {
        until = default;
        if (!_failureWindows.TryGetValue(worldId, out var window))
        {
            return false;
        }

        lock (window)
        {
            until = window.BackoffUntil;
            return window.InBackoff(now);
        }
    }

    private void RecordWorldSuccess(uint worldId)
    {
        var window = _failureWindows.GetOrAdd(worldId, static _ => new UniversalisFailureWindow());
        lock (window)
        {
            window.RecordSuccess(DateTime.Now);
        }
    }

    /// <summary>記一次暫時性失敗；這次觸發退避時回 true，並寫一行 Warning。</summary>
    private bool RecordWorldFailure(uint worldId, string worldName, string what, out DateTime until)
    {
        var window = _failureWindows.GetOrAdd(worldId, static _ => new UniversalisFailureWindow());
        TimeSpan? backoff;
        int failures, requests;
        var now = DateTime.Now;
        lock (window)
        {
            backoff = window.RecordFailure(now);
            until = window.BackoffUntil;
            failures = window.FailuresInWindow;
            requests = window.RequestsInWindow;
        }

        if (backoff is { } d)
        {
            Logger.LogWarning(
                "universalis 對世界「{WorldName}」近 {WindowMinutes} 分鐘 {Requests} 次請求有 {Failures} 次失敗(這次是{What}),暫停對這個世界查價 {Minutes} 分鐘;這段時間要查的道具先記著,暫停結束後再整批送出。",
                worldName, (int)UniversalisFailureWindow.Window.TotalMinutes, requests, failures, what,
                (int)Math.Round(d.TotalMinutes));
            return true;
        }

        return false;
    }

    // lambda 放在這裡而不是迴圈裡：捕獲迴圈變數時，每一輪開頭就配置閉包物件（沒到期的那幾輪也是）。
    private void QueueDueWorld(uint worldId)
    {
        HashSet<uint>? due = null;
        lock (_queueLock)
        {
            if (_queueWorldItemIds.TryGetValue(worldId, out var entry) && entry.Item1 < DateTime.Now)
            {
                _queueWorldItemIds.TryRemove(worldId, out _);
                due = entry.Item2;
            }
        }

        if (due != null)
        {
            SendQueuedBatch(due, worldId);
        }
    }

    private void SendQueuedBatch(HashSet<uint> items, uint worldId)
    {
        Interlocked.Add(ref _queuedCount, items.Count);
        UniversalisQueue.QueueBackgroundWorkItemAsync(token => RetrieveMarketBoardPrices(items, worldId, token));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Logger.LogTrace("Stopping service {Type} ({This})", GetType().Name, this);
        await base.StopAsync(cancellationToken);
        FlushSuccessTally();
        await Task.Run(() => SaveBaselines(true));
        Logger.LogTrace("Stopped service {Type} ({This})", GetType().Name, this);
    }


    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 停用外掛或關閉遊戲時 stoppingToken 被取消是正常收工，刻意吞掉不記成錯誤。
        try
        {
            await Task.Run(LoadBaselines, stoppingToken);
            await LoadKnownWorldsAsync(stoppingToken);
            await BackgroundProcessing(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// 取一次 universalis 認得的世界清單,拿它當「這個世界查不查得到」的判準。
    /// 取不到就什麼都不做:UniversalisAvailability 會維持樂觀模式照樣送請求。
    /// </summary>
    private async Task LoadKnownWorldsAsync(CancellationToken token)
    {
        try
        {
            var response = await HttpClient.GetAsync("https://universalis.app/api/v2/worlds", token);
            if (!response.IsSuccessStatusCode)
            {
                Logger.LogInformation(
                    "取得 universalis 世界清單失敗(HTTP {StatusCode}),本次改用樂觀模式:照樣送出查價請求。",
                    (int)response.StatusCode);
                return;
            }

            var value = await response.Content.ReadAsStringAsync(token);
            var worlds = JsonConvert.DeserializeObject<List<UniversalisWorld>>(value);
            if (worlds == null || worlds.Count == 0)
            {
                Logger.LogInformation(
                    "universalis 世界清單解析不出內容,本次改用樂觀模式:照樣送出查價請求。");
                return;
            }

            _universalisAvailability.SetKnownWorlds(worlds.Select(c => c.id));
            Logger.LogInformation(
                "universalis 認得 {Count} 個世界,查價會依這份清單過濾。",
                worlds.Count);
        }
        catch (HttpRequestException ex) when (IsResponseTooLarge(ex))
        {
            Logger.LogWarning(
                "universalis 的世界清單回應超過 {LimitMb} MB 上限,已放棄這次回應;本次改用樂觀模式:照樣送出查價請求。",
                MaxResponseBytes / (1024 * 1024));
        }
        catch (TaskCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogInformation(
                ex,
                "取得 universalis 世界清單時發生例外,本次改用樂觀模式:照樣送出查價請求。");
        }
    }

    private async Task BackgroundProcessing(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var workItem =
                await UniversalisQueue.DequeueAsync(stoppingToken);

            try
            {
                await workItem(stoppingToken);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex,
                    "Error occurred executing {WorkItem}.", nameof(workItem));
            }
        }
    }

    public event ItemPriceRetrievedDelegate? ItemPriceRetrieved;
    public event ItemPriceAbandonedDelegate? ItemPriceAbandoned;

    /// <summary>這批不會再有 <see cref="ItemPriceRetrieved"/>：通知快取解除「排著」，否則它們要到重載才會再更新。</summary>
    private void Abandon(IEnumerable<uint> itemIds, uint worldId, bool noData)
    {
        var ids = itemIds.ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        foreach (var itemId in ids)
        {
            _backgroundKeys.TryRemove((itemId, worldId), out _);
        }

        Interlocked.Add(ref noData ? ref _abandonedNoData : ref _abandonedTransient, ids.Length);
        _ = _framework.RunOnFrameworkThread(() => ItemPriceAbandoned?.Invoke(ids, worldId, noData));
    }

    private int _abandonedNoData, _abandonedTransient;

    public void SetSaleHistoryLimit(int limit)
    {
    }

    public void Initialise()
    {
    }

    public void QueuePriceCheck(uint itemId, uint worldId)
    {
        QueuePriceCheck(itemId, worldId, false);
    }

    public void QueuePriceCheck(uint itemId, uint worldId, bool backgroundRefresh)
    {
        // universalis 認不得的世界(以及還沒登入、拿不到世界時的 worldId 0)直接丟掉,
        // 不排程也不記錄(這個方法會被表格的每一列呼叫,記 log 會洗版)。
        if (!_universalisAvailability.IsWorldSupported(worldId))
        {
            return;
        }

        // 介面按鈕會直接呼叫這裡、不經 MarketCache，所以這層也要擋。
        if (!_marketable.IsMarketable(itemId))
        {
            return;
        }

        if (backgroundRefresh)
        {
            _backgroundKeys[(itemId, worldId)] = default;
        }
        else
        {
            _backgroundKeys.TryRemove((itemId, worldId), out _);
        }
        HashSet<uint>? full = null;
        lock (_queueLock)
        {
            if (!_queueWorldItemIds.TryGetValue(worldId, out var entry))
            {
                entry = (DateTime.Now.AddSeconds(QueueTime), []);
                _queueWorldItemIds[worldId] = entry;
            }

            entry.Item2.Add(itemId);
            if (entry.Item2.Count >= MaxBatchSize)
            {
                _queueWorldItemIds.TryRemove(worldId, out _);
                full = entry.Item2;
            }
        }

        if (full != null)
        {
            SendQueuedBatch(full, worldId);
        }
    }

    /// <summary>
    /// 加入、取數、移出一律在 <see cref="_queueLock"/> 內（呼叫端有執行緒池也有框架執行緒）；移出去的 HashSet 之後不會再被加入。
    /// 框架執行緒的到期掃描不拿鎖列舉（ConcurrentDictionary 可以），到期與否在鎖內重查。
    /// </summary>
    private readonly object _queueLock = new();
    private readonly ConcurrentDictionary<uint, (DateTime,HashSet<uint>)> _queueWorldItemIds = new();
    private readonly ReusableDictionaryEnumerator<uint, (DateTime,HashSet<uint>)> _queueEnumerator = new();
    private int _queuedCount;

    public event ItemPriceConfirmedDelegate? ItemPriceConfirmed;

    public void QueueBackgroundRefresh(uint itemId, uint worldId, DateTime cachedLastUpdate)
    {
        if (!_universalisAvailability.IsWorldSupported(worldId) || !_marketable.IsMarketable(itemId))
        {
            return;
        }

        PrecheckSkip skip;
        if (!_baselinesLoaded)
        {
            skip = PrecheckSkip.NoBaseline;
        }
        else if (_precheckExcluded.TryGet(itemId, worldId, out var excluded))
        {
            skip = excluded;
        }
        else
        {
            _baselines.TryGet(itemId, worldId, out var baseline);
            skip = UploadTimePrecheck.Eligibility(baseline, cachedLastUpdate, DateTime.Now,
                _hostedUniversalisConfiguration.SaleHistoryLimit);
        }

        if (skip != PrecheckSkip.None)
        {
            CountSkip(skip, 1);
        }

        PrecheckGroup? ready = null;
        List<uint>? directBatch = null;
        lock (_precheckLock)
        {
            if (!_precheckPending.TryGetValue(worldId, out var group))
            {
                group = new PrecheckGroup { Due = DateTime.Now.AddSeconds(QueueTime) };
                _precheckPending[worldId] = group;
                RecomputePrecheckDue();
            }

            if (skip == PrecheckSkip.None)
            {
                group.Candidates[itemId] = cachedLastUpdate;
                if (group.Candidates.Count >= PrecheckBatchSize)
                {
                    _precheckPending.Remove(worldId);
                    RecomputePrecheckDue();
                    MarkPrecheckOutstanding(worldId);
                    ready = group;
                }
            }
            else
            {
                group.Direct.Add(itemId);
                if (group.Direct.Count >= MaxBatchSize)
                {
                    directBatch = new List<uint>(group.Direct);
                    group.Direct.Clear();
                }
            }
        }

        if (ready != null)
        {
            EnqueuePrecheck(ready, worldId);
        }

        // 湊滿一整批的直接送：整批不會產生零頭，和改前同樣是一次查價＋一次成交紀錄。
        if (directBatch != null)
        {
            foreach (var id in directBatch)
            {
                QueuePriceCheck(id, worldId, true);
            }
        }
    }

    private void CountSkip(PrecheckSkip skip, int count)
    {
        switch (skip)
        {
            case PrecheckSkip.NoBaseline:
                Interlocked.Add(ref _skipNoBaseline, count);
                break;
            case PrecheckSkip.Mismatch:
                Interlocked.Add(ref _skipMismatch, count);
                break;
            case PrecheckSkip.Stale:
                Interlocked.Add(ref _skipStale, count);
                break;
            case PrecheckSkip.SaleWindow:
                Interlocked.Add(ref _skipWindow, count);
                break;
            case PrecheckSkip.NoTime:
                Interlocked.Add(ref _skipNoTime, count);
                break;
        }
    }

    /// <summary>呼叫端持有 <see cref="_precheckLock"/>。</summary>
    private void RecomputePrecheckDue()
    {
        var earliest = long.MaxValue;
        foreach (var group in _precheckPending.Values)
        {
            earliest = Math.Min(earliest, group.Due.Ticks);
        }

        Volatile.Write(ref _precheckEarliestDueTicks, earliest);
    }

    /// <summary>框架執行緒。到期的世界：夠 <see cref="MinPrecheckBatch"/> 件就先問，不夠就直接完整抓取。</summary>
    private void FlushDuePrechecks()
    {
        var now = DateTime.Now;
        _precheckDue.Clear();
        lock (_precheckLock)
        {
            foreach (var (worldId, group) in _precheckPending)
            {
                if (group.Due <= now)
                {
                    _precheckDue.Add((worldId, group));
                    if (group.Candidates.Count >= MinPrecheckBatch)
                    {
                        MarkPrecheckOutstanding(worldId);
                    }
                }
            }

            foreach (var due in _precheckDue)
            {
                _precheckPending.Remove(due.WorldId);
            }

            RecomputePrecheckDue();
        }

        foreach (var (worldId, group) in _precheckDue)
        {
            if (group.Candidates.Count >= MinPrecheckBatch)
            {
                EnqueuePrecheck(group, worldId);
                continue;
            }

            Interlocked.Add(ref _skipSmall, group.Candidates.Count);
            foreach (var itemId in group.Direct)
            {
                QueuePriceCheck(itemId, worldId, true);
            }

            foreach (var itemId in group.Candidates.Keys)
            {
                QueuePriceCheck(itemId, worldId, true);
            }
        }

        _precheckDue.Clear();
    }

    private void EnqueuePrecheck(PrecheckGroup group, uint worldId)
    {
        Interlocked.Add(ref _queuedCount, group.Candidates.Count + group.Direct.Count);
        UniversalisQueue.QueueBackgroundWorkItemAsync(token => PrecheckUploadTimesAsync(group, worldId, token));
    }

    /// <summary>
    /// 先問一批的上傳時間（一次 aggregated 請求）。沒變的只送 <see cref="ItemPriceConfirmed"/>；其餘連同不先問的合成一組完整抓取。
    /// 失敗不重試：整組照完整抓取；同一世界連續失敗 <see cref="PrecheckFailureStreak.Threshold"/> 次才冷卻 <see cref="PrecheckCooldown.Duration"/>，
    /// 冷卻中每 <see cref="PrecheckCooldown.ProbeInterval"/> 放行一批當探針，成功就解除。
    /// </summary>
    private async Task PrecheckUploadTimesAsync(PrecheckGroup group, uint worldId, CancellationToken token)
    {
        var items = group.Candidates;
        var total = items.Count + group.Direct.Count;
        var handedOff = false;
        var forwarded = false;
        try
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (InWorldBackoff(worldId, DateTime.Now, out var backoffUntil))
            {
                Defer(worldId, backoffUntil, group.Direct, items, true);
                handedOff = true;
                return;
            }

            if (InSharedPause(worldId, total, out var sharedUntil))
            {
                Defer(worldId, sharedUntil, group.Direct, items, true);
                handedOff = true;
                return;
            }

            if (InRateLimitPause(out var rateLimitUntil))
            {
                Defer(worldId, rateLimitUntil, group.Direct, items, true);
                handedOff = true;
                return;
            }

            // 額度先判：額度不足時不佔掉探針的時段。
            var gate = _precheckBudget.CanAttempt ? _precheckCooldown.Check(worldId, DateTime.Now) : PrecheckCooldownGate.Skip;
            if (gate == PrecheckCooldownGate.Skip)
            {
                Interlocked.Add(ref _skipThrottled, items.Count);
                handedOff = forwarded = ForwardOnFramework(group.Direct.Concat(items.Keys).ToList(), worldId, null);
                return;
            }

            var (times, unsupported, failure, transient, rateLimited) = await QueryAggregatedAsync(items.Keys, worldId, token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            Interlocked.Increment(ref _pcBatches);
            Interlocked.Add(ref _pcItems, items.Count);
            if (times == null && rateLimited)
            {
                // 比照完整抓取遇 429：整組等一分鐘再完整抓取；不立刻改送、也不算進連續失敗（不觸發冷卻）。
                _precheckBudget.RecordFailure();
                Interlocked.Add(ref _pcRateLimited, total);
                Logger.LogWarning(
                    "universalis 回報請求過於頻繁(HTTP 429),先問上傳時間這批 {Count} 件一分鐘後改完整抓取。若你同時開著多個會查市場的外掛,這是最常見的原因。",
                    total);
                if (gate == PrecheckCooldownGate.Probe)
                {
                    Logger.LogInformation(
                        "universalis 先問上傳時間的冷卻探針遇到 HTTP 429(世界 id {WorldId}),維持冷卻,{Minutes} 分鐘後再試一批。",
                        worldId, (int)PrecheckCooldown.ProbeInterval.TotalMinutes);
                }

                Defer(worldId, MarkRateLimited(), group.Direct.Concat(items.Keys), null, true);
                handedOff = true;
                LogBudgetExhaustedOnce();
                return;
            }

            if (times == null)
            {
                _precheckBudget.RecordFailure();
                var cooling = _precheckFailureStreak.RecordFailure(worldId);
                var enteredCooldown = cooling && _precheckCooldown.Enter(worldId, DateTime.Now);

                Interlocked.Add(ref _pcFailed, items.Count);
                var triggered = false;
                if (transient)
                {
                    triggered = RecordWorldFailure(worldId, WorldLabel(worldId), "先問上傳時間 " + failure, out backoffUntil);
                }
                if (unsupported != null)
                {
                    foreach (var itemId in unsupported)
                    {
                        _precheckExcluded.MarkUnsupported(itemId, worldId);
                    }
                }

                if (enteredCooldown)
                {
                    Logger.LogInformation(
                        "universalis 先問上傳時間連續失敗 {Streak} 次(世界 id {WorldId},{Reason}),這批 {Count} 件照舊完整抓取;這個世界進入冷卻,{Minutes} 分鐘內不先問,期間每 {Probe} 分鐘試一批,成功就解除。",
                        _precheckFailureStreak.Count(worldId), worldId, failure, items.Count,
                        (int)PrecheckCooldown.Duration.TotalMinutes, (int)PrecheckCooldown.ProbeInterval.TotalMinutes);
                }
                else if (gate == PrecheckCooldownGate.Probe)
                {
                    Logger.LogInformation(
                        "universalis 先問上傳時間的冷卻探針失敗(世界 id {WorldId},{Reason}),維持冷卻,{Minutes} 分鐘後再試一批。",
                        worldId, failure, (int)PrecheckCooldown.ProbeInterval.TotalMinutes);
                }

                if (triggered)
                {
                    // 照先問失敗的既有語意改完整抓取，只是延到退避結束才送。
                    Defer(worldId, backoffUntil, group.Direct.Concat(items.Keys), null, true);
                    handedOff = true;
                }
                else
                {
                    handedOff = forwarded = ForwardOnFramework(group.Direct.Concat(items.Keys).ToList(), worldId, null);
                }

                LogBudgetExhaustedOnce();
                return;
            }

            RecordWorldSuccess(worldId);
            _precheckFailureStreak.RecordSuccess(worldId);
            if (_precheckCooldown.Release(worldId))
            {
                if (gate == PrecheckCooldownGate.Probe)
                {
                    Logger.LogInformation("universalis 先問上傳時間的冷卻探針成功(世界 id {WorldId}),解除冷卻,恢復先問。", worldId);
                }
                else
                {
                    Logger.LogInformation("universalis 先問上傳時間冷卻到期後先問成功(世界 id {WorldId}),解除冷卻。", worldId);
                }
            }

            var now = DateTime.Now;
            var confirmed = new List<(uint ItemId, DateTime Expected, int SaleCount)>();
            var refetch = new List<uint>(group.Direct);
            var noTime = 0;
            foreach (var (itemId, cachedLastUpdate) in items)
            {
                if (unsupported != null && unsupported.Contains(itemId))
                {
                    _precheckExcluded.MarkUnsupported(itemId, worldId);
                }

                if (!_baselines.TryGet(itemId, worldId, out var baseline) || baseline == null)
                {
                    Interlocked.Increment(ref _pcMissing);
                    refetch.Add(itemId);
                    continue;
                }

                times.TryGetValue(itemId, out var aggregatedTime);
                switch (UploadTimePrecheck.Decide(baseline, aggregatedTime, now, out var saleCount))
                {
                    case PrecheckOutcome.Unchanged:
                        _baselines.Set(itemId, worldId, baseline.WithStamp(now));
                        confirmed.Add((itemId, cachedLastUpdate, saleCount));
                        break;
                    case PrecheckOutcome.Changed:
                        Interlocked.Increment(ref _pcChanged);
                        refetch.Add(itemId);
                        break;
                    case PrecheckOutcome.MissingTime:
                        // 同一件沒有時間通常下一輪也沒有；不排除的話每輪都重花先問的請求。
                        Interlocked.Increment(ref _pcMissing);
                        _precheckExcluded.MarkNoTime(itemId, worldId);
                        noTime++;
                        refetch.Add(itemId);
                        break;
                    default:
                        Interlocked.Increment(ref _pcWindow);
                        refetch.Add(itemId);
                        break;
                }
            }

            Interlocked.Add(ref _pcUnchanged, confirmed.Count);
            if (noTime > 0)
            {
                _pcMissingByWorld.AddOrUpdate(WorldLabel(worldId), noTime, (_, n) => n + noTime);
            }

            _precheckBudget.RecordResult(total, refetch.Count, MaxBatchSize, items.Count, noTime);
            handedOff = forwarded = ForwardOnFramework(refetch, worldId, confirmed.Count == 0 ? null : (confirmed, now));
            LogBudgetExhaustedOnce();
            SaveBaselines(false);
            TallyPrecheck();
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Logger.LogError(ex, "universalis 先問上傳時間發生未預期的例外(世界 id {WorldId},{Count} 件)。", worldId, total);
            if (!handedOff)
            {
                Abandon(group.Direct.Concat(items.Keys), worldId, false);
            }
        }
        finally
        {
            ReleaseQueued(total);
            if (!forwarded)
            {
                PrecheckDone(worldId);
            }
        }
    }

    /// <summary>
    /// 確認回框架執行緒送（事件契約）；要完整抓取的進 <see cref="StageRefetch"/> 併批。
    /// 這組先問的「排著」記號在同一個框架執行緒回呼裡解除、早於暫存判斷，零頭才不會被當成還有先問在排而多等。回傳 true＝已接手解除記號。
    /// </summary>
    private bool ForwardOnFramework(List<uint> refetch, uint worldId,
        (List<(uint ItemId, DateTime Expected, int SaleCount)> Items, DateTime Now)? confirmed)
    {
        _ = _framework.RunOnFrameworkThread(() =>
        {
            PrecheckDone(worldId);
            if (confirmed is { } c)
            {
                foreach (var (itemId, expected, saleCount) in c.Items)
                {
                    ItemPriceConfirmed?.Invoke(itemId, worldId, expected, c.Now, saleCount);
                }
            }

            StageRefetch(refetch, worldId);
        });
        return true;
    }

    /// <summary>只在查價佇列上呼叫（<see cref="_worldNames"/> 不是執行緒安全的）。查不到名稱時回世界 id。</summary>
    private string WorldLabel(uint worldId)
    {
        if (_worldNames.TryGetValue(worldId, out var name))
        {
            return name;
        }

        var world = _worldSheet.GetRowOrDefault(worldId);
        if (world == null)
        {
            return worldId.ToString(CultureInfo.InvariantCulture);
        }

        name = world.Value.Name.ExtractText();
        _worldNames[worldId] = name;
        return name;
    }

    private void LogBudgetExhaustedOnce()
    {
        if (!_precheckBudget.CanAttempt && Interlocked.Exchange(ref _precheckBudgetLogged, 1) == 0)
        {
            Logger.LogInformation(
                "universalis 先問上傳時間省下的請求不夠抵銷它自己的成本(額度 {Credit:0.0}),本次載入之後背景更新改回每次完整抓取,不會比改前多送請求。",
                _precheckBudget.Credit);
        }
    }

    /// <summary>
    /// 一次 aggregated 請求。回傳各道具這個世界的上傳時間（沒列＝null）與對方認不得的道具；
    /// 失敗時 Times 為 null、Failure 為原因、Transient＝對方暫時性問題（同 <see cref="IsTransientStatus"/>）、RateLimited＝HTTP 429；取消時三者皆 null。
    /// </summary>
    private async Task<(Dictionary<uint, long?>? Times, HashSet<uint>? Unsupported, string? Failure, bool Transient, bool RateLimited)> QueryAggregatedAsync(
        IEnumerable<uint> itemIds, uint worldId, CancellationToken token)
    {
        var ids = itemIds.ToList();
        var url = $"https://universalis.app/api/v2/aggregated/{worldId}/{string.Join(",", ids)}";
        try
        {
            Interlocked.Increment(ref _requestsSent);
            using var response = await HttpClient.GetAsync(url, token);
            var fetchedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                // TCToolbox 只採信單件的 400，多件的送了也不收。
                if (ids.Count == 1 && _hub.Publish(worldId, ids.ToArray(), 400, null, fetchedAtMs))
                {
                    Interlocked.Increment(ref _hubPublished);
                }

                // 全部認不得時對方回 400；當成這批都不支援，本場不再先問它們。
                return (null, new HashSet<uint>(ids), "HTTP 400", false, false);
            }

            if (!response.IsSuccessStatusCode)
            {
                var transient = IsTransientStatus(response.StatusCode) || response.StatusCode == HttpStatusCode.TooManyRequests;
                if (transient)
                {
                    ReportHubFailure(response.StatusCode, RetryAfterSeconds(response));
                }

                return (null, null, $"HTTP {(int)response.StatusCode}", IsTransientStatus(response.StatusCode),
                    response.StatusCode == HttpStatusCode.TooManyRequests);
            }

            var value = await response.Content.ReadAsStringAsync(token);
            if (!LooksLikeJson(value))
            {
                ReportHubFailure(response.StatusCode);
                return (null, null, Snippet(value), true, false);
            }

            var parsed = JsonConvert.DeserializeObject<AggregatedUploadTimesResponse>(value);
            if (parsed?.results == null)
            {
                return (null, null, "回應沒有 results", false, false);
            }

            if (_hub.Publish(worldId, ids.ToArray(), 200, value, fetchedAtMs))
            {
                Interlocked.Increment(ref _hubPublished);
            }

            var times = new Dictionary<uint, long?>(parsed.results.Count);
            foreach (var result in parsed.results)
            {
                if (result == null)
                {
                    continue;
                }

                long? time = null;
                if (result.worldUploadTimes != null)
                {
                    foreach (var upload in result.worldUploadTimes)
                    {
                        if (upload != null && upload.worldId == worldId)
                        {
                            time = upload.timestamp;
                            break;
                        }
                    }
                }

                times[result.itemId] = time;
            }

            return (times, parsed.failedItems is { Count: > 0 } failed ? new HashSet<uint>(failed) : null, null, false, false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return (null, null, null, false, false);
        }
        catch (OperationCanceledException)
        {
            ReportHubFailure(null);
            return (null, null, "連線逾時", true, false);
        }
        catch (HttpRequestException ex) when (!IsResponseTooLarge(ex))
        {
            if (IsTransientStatus(ex.StatusCode))
            {
                ReportHubFailure(ex.StatusCode);
            }

            return (null, null, ex.GetType().Name + ": " + ex.Message, IsTransientStatus(ex.StatusCode), false);
        }
        catch (Exception ex)
        {
            return (null, null, ex.GetType().Name + ": " + ex.Message, false, false);
        }
    }

    /// <summary>完整抓取成功後更新基準；建不出基準（沒有上傳時間、成交紀錄失敗或截斷）就移除，下次照完整抓取。</summary>
    private void RecordBaseline(PricingAPIResponse item, uint worldId, Dictionary<uint, long?>? historyUploadTimes,
        DateTime fetchedAt, int windowDays)
    {
        long? historyTime = null;
        historyUploadTimes?.TryGetValue(item.itemID, out historyTime);
        var uploadTime = UploadTimeFallback.Resolve(item.lastUploadTime, historyTime, out _);
        var historyOk = historyUploadTimes != null;
        var truncated = item.recentHistory is { Length: >= HistoryEntriesToReturn };
        var baseline = UploadBaseline.FromFetch(uploadTime, item.recentHistory, historyOk, truncated, fetchedAt, windowDays);
        if (baseline == null)
        {
            CountBaselineMiss(UploadBaseline.MissReason(uploadTime, historyOk, truncated), item, worldId);
            _baselines.Remove(item.itemID, worldId);
        }
        else
        {
            _baselines.Set(item.itemID, worldId, baseline);
        }
    }

    /// <summary>建不出基準的件數依原因分；全部走 Interlocked，彙總時歸零。</summary>
    private int _bmHistoryFailed, _bmNoUploadTime, _bmNoData, _bmTruncated, _bmBackground;

    private void CountBaselineMiss(BaselineMiss reason, PricingAPIResponse item, uint worldId)
    {
        switch (reason)
        {
            case BaselineMiss.HistoryFailed:
                Interlocked.Increment(ref _bmHistoryFailed);
                break;
            case BaselineMiss.NoUploadTime:
                Interlocked.Increment(ref _bmNoUploadTime);
                if (item.listings is not { Length: > 0 } && item.recentHistory is not { Length: > 0 })
                {
                    Interlocked.Increment(ref _bmNoData);
                }

                break;
            case BaselineMiss.HistoryTruncated:
                Interlocked.Increment(ref _bmTruncated);
                break;
            default:
                return;
        }

        if (_backgroundKeys.ContainsKey((item.itemID, worldId)))
        {
            Interlocked.Increment(ref _bmBackground);
        }
    }

    /// <summary>沒有建不出基準的件數時回 null。</summary>
    private string? TakeBaselineMissSummary()
    {
        var historyFailed = Interlocked.Exchange(ref _bmHistoryFailed, 0);
        var noUploadTime = Interlocked.Exchange(ref _bmNoUploadTime, 0);
        var noData = Interlocked.Exchange(ref _bmNoData, 0);
        var truncated = Interlocked.Exchange(ref _bmTruncated, 0);
        var background = Interlocked.Exchange(ref _bmBackground, 0);
        var total = historyFailed + noUploadTime + truncated;
        if (total == 0)
        {
            return null;
        }

        return $"universalis 完整抓取後建不出上傳時間基準 {total} 件(其中背景更新 {background} 件;同一段時間):"
               + $"成交紀錄請求失敗 {historyFailed}、沒有上傳時間 {noUploadTime}(其中沒有掛單也沒有成交 {noData})、"
               + $"成交紀錄頂到 {HistoryEntriesToReturn} 筆上限 {truncated}。這些道具下次背景更新照舊完整抓取。";
    }

    private void LoadBaselines()
    {
        try
        {
            var status = _baselines.Load(_baselinePath, DateTime.Now, out var loaded, out var stale, out var error);
            switch (status)
            {
                case UploadBaselineStore.LoadStatus.Missing:
                    Logger.LogInformation("universalis 上傳時間基準:沒有基準檔,從空白開始(背景更新先照舊完整抓取,抓過的會記下來)。");
                    break;
                case UploadBaselineStore.LoadStatus.Loaded:
                    Logger.LogInformation("universalis 上傳時間基準從檔案載入 {Loaded} 筆({Stale} 筆過舊捨棄)。", loaded, stale);
                    break;
                default:
                    Logger.LogWarning(
                        "universalis 上傳時間基準檔讀不了,已改名成 .bad、從空白開始(背景更新先照舊完整抓取):{Error}",
                        error?.Message);
                    break;
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "universalis 上傳時間基準載入時發生例外,從空白開始。");
        }
        finally
        {
            _baselinesLoaded = true;
        }
    }

    /// <summary>不在框架執行緒呼叫。非強制時最多每 <see cref="BaselineSaveInterval"/> 寫一次；載入完成前不寫（免得蓋掉檔案）。</summary>
    private void SaveBaselines(bool force)
    {
        if (!_baselinesLoaded)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (!force && now - Interlocked.Read(ref _baselineLastSaveTicks) < (long)BaselineSaveInterval.TotalMilliseconds)
        {
            return;
        }

        if (Interlocked.Exchange(ref _baselineSaving, 1) != 0)
        {
            return;
        }

        try
        {
            Interlocked.Exchange(ref _baselineLastSaveTicks, now);
            var error = _baselines.SaveIfDirty(_baselinePath);
            if (error != null && Interlocked.Exchange(ref _baselineSaveFailureLogged, 1) == 0)
            {
                Logger.LogWarning("universalis 上傳時間基準存檔失敗,下次再試(只提醒一次):{Error}", error.Message);
            }
        }
        finally
        {
            Volatile.Write(ref _baselineSaving, 0);
        }
    }

    private void ReleaseQueued(int count)
    {
        if (count > 0)
        {
            Interlocked.Add(ref _queuedCount, -count);
        }
    }

    /// <summary>
    /// 這個 HTTP 狀態碼算不算「等一下再試就可能會好」。
    ///
    /// 5xx 一律算(含 Cloudflare 自己的 520/521/522/523/524——universalis 擋在 Cloudflare
    /// 後面,原站慢的時候回的是這些碼而不是 universalis 自己的錯誤)。
    /// 408/425 也算。其餘 4xx 都是「請求本身不對」,重試不會變好。
    /// </summary>
    private static bool IsTransientStatus(HttpStatusCode? statusCode)
    {
        if (statusCode == null)
        {
            // 連線失敗、DNS、TLS、逾時——都當成暫時性。
            return true;
        }

        var code = (int)statusCode.Value;
        return code == 408 || code == 425 || code >= 500;
    }

    /// <summary>
    /// 一批道具最多取回幾筆成交紀錄。
    ///
    /// 🔴 這同時是「N 日成交數」的上界:取回幾筆,那個數字就最多是幾。
    ///    時間窗由 entriesWithin 決定,所以這個值只要夠大就不影響正確性;
    ///    設定容許的最大時間窗是 30 天,實測單一道具約 900 筆,這裡留兩倍餘裕。
    /// </summary>
    private const int HistoryEntriesToReturn = 2000;

    private readonly ConcurrentDictionary<uint, byte> _historyUnavailableLoggedWorlds = new();

    private int _historySuccessCount;
    private int _historyFailureCount;
    private long _historyWindowStartTicks = DateTime.UtcNow.Ticks;
    private static readonly long HistorySummaryIntervalTicks = TimeSpan.FromHours(1).Ticks;

    /// <summary>
    /// 查這一批道具的成交歷史,填進各自的 <c>recentHistory</c>。
    /// 回傳成交紀錄回應裡各道具的 lastUploadTime（只供上傳時間比對）；請求失敗或取消時回 null。
    ///
    /// ⚠️ 這支不擲例外、也不動世界的可用性判定與重試計數:成交歷史只餵
    ///    「N 日成交數」與「最後成交日期」,拿不到的代價是那兩個值留空,
    ///    價格本身照樣送得出去。把它併進主請求的失敗處理會讓價格一起掉。
    /// </summary>
    private async Task<Dictionary<uint, long?>?> MergeRecentHistoryAsync(List<PricingAPIResponse> pricings,
        string itemIdsString, int itemCount, uint worldId, string worldName, CancellationToken token)
    {
        if (pricings.Count == 0 || token.IsCancellationRequested)
        {
            return null;
        }

        // entriesWithin 讓時間窗對上使用者設定的天數,否則這個端點只給大約 7 天,
        // 把上限調到 7 天以上的人會拿到偏少的成交數。
        var withinSeconds = Math.Max(1, _hostedUniversalisConfiguration.SaleHistoryLimit) * 86400L;
        // 世界用 id 不用名稱：與先問的 aggregated 一致，不依賴對方解析繁中世界名（兩種回應實測逐位元組相同）。
        var url = $"https://universalis.app/api/v2/history/{worldId}/{itemIdsString}"
                  + $"?entriesWithin={withinSeconds}&entriesToReturn={HistoryEntriesToReturn}";

        try
        {
            Interlocked.Increment(ref _requestsSent);
            var response = await HttpClient.GetAsync(url, token);
            if (!response.IsSuccessStatusCode)
            {
                ReportHistoryUnavailable(worldId, worldName, ((int)response.StatusCode).ToString());
                return null;
            }

            var value = await response.Content.ReadAsStringAsync(token);
            if (!LooksLikeJson(value))
            {
                ReportHistoryUnavailable(worldId, worldName, Snippet(value));
                return null;
            }

            var byItem = new Dictionary<uint, RecentHistory[]?>();
            var uploadTimes = new Dictionary<uint, long?>();
            if (itemCount == 1)
            {
                var single = JsonConvert.DeserializeObject<HistoryAPIResponse>(value);
                if (single != null)
                {
                    byItem[single.itemID] = single.entries;
                    uploadTimes[single.itemID] = single.lastUploadTime;
                }
            }
            else
            {
                var multi = JsonConvert.DeserializeObject<HistoryMultiRequest>(value);
                if (multi?.items != null)
                {
                    foreach (var entry in multi.items.Values)
                    {
                        byItem[entry.itemID] = entry.entries;
                        uploadTimes[entry.itemID] = entry.lastUploadTime;
                    }
                }
            }

            foreach (var pricing in pricings)
            {
                // 沒有成交資料的道具會整筆缺席,那不是錯誤 —— 留 null 讓
                // MarketPricing 走「沒有歷史」那條路。
                if (byItem.TryGetValue(pricing.itemID, out var entries))
                {
                    pricing.recentHistory = entries;
                    if (entries != null && entries.Length >= HistoryEntriesToReturn)
                    {
                        ReportHistoryTruncated(pricing.itemID, entries.Length);
                    }
                }
            }

            RecordHistoryOutcome(true);
            return uploadTimes;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // HttpClient 自己逾時：照失敗記，不然逾時的批次從成敗統計裡消失。
            ReportHistoryUnavailable(worldId, worldName, "連線逾時");
        }
        catch (OperationCanceledException)
        {
            // 關閉/登出。成交歷史不是必需品。
        }
        catch (HttpRequestException ex) when (IsResponseTooLarge(ex))
        {
            RecordHistoryOutcome(false);
            ReportResponseTooLarge("成交歷史", worldName, itemCount);
        }
        catch (HttpRequestException ex)
        {
            ReportHistoryUnavailable(worldId, worldName, ex.Message);
        }

        return null;
    }

    private int _historyTruncationLogged;

    /// <summary>
    /// 取回的筆數頂到上限 ⇒ 這個道具的「N 日成交數」是下界而不是真值。
    /// 整個 session 只寫一次。
    /// </summary>
    private void ReportHistoryTruncated(uint itemId, int count)
    {
        if (Interlocked.Exchange(ref _historyTruncationLogged, 1) == 0)
        {
            Logger.LogInformation(
                "universalis 的成交歷史取回筆數頂到上限(道具 {ItemId} 拿到 {Count} 筆),"
                + "這類成交極頻繁的道具,畫面上的「N 日成交數」會偏低。只提醒一次。",
                itemId, count);
        }
    }

    /// <summary>
    /// 每個世界只提醒一次,避免變成另一種形式的洗版。
    /// </summary>
    private void ReportHistoryUnavailable(uint worldId, string worldName, string reason)
    {
        RecordHistoryOutcome(false);
        if (_historyUnavailableLoggedWorlds.TryAdd(worldId, default))
        {
            Logger.LogInformation(
                "universalis 對世界「{WorldName}」(id {WorldId})的成交歷史查不到({Reason})。"
                + "價格與掛售不受影響,只有「N 日成交數」與最後成交日期會是空的。每個世界只提醒一次。",
                worldName, worldId, reason);
        }
    }

    /// <summary>
    /// 每小時彙總一次成交歷史的成敗，只在這一小時真的有失敗時寫。
    /// 逐世界的首次 Information 仍然照舊，這裡補的是「之後還在不在失敗」。
    ///
    /// 跑在執行緒池（HttpClient 的延續）上，所以全程 Interlocked；
    /// CAS 換窗口起點讓同一個窗口只有一條執行緒寫得出來。
    /// </summary>
    private void RecordHistoryOutcome(bool success)
    {
        if (success)
        {
            Interlocked.Increment(ref _historySuccessCount);
        }
        else
        {
            Interlocked.Increment(ref _historyFailureCount);
        }

        var now = DateTime.UtcNow.Ticks;
        var windowStart = Interlocked.Read(ref _historyWindowStartTicks);
        if (now - windowStart < HistorySummaryIntervalTicks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _historyWindowStartTicks, now, windowStart) != windowStart)
        {
            return;
        }

        var failures = Interlocked.Exchange(ref _historyFailureCount, 0);
        var successes = Interlocked.Exchange(ref _historySuccessCount, 0);
        if (failures == 0)
        {
            return;
        }

        Logger.LogInformation(
            "本小時 成交歷史 成功 {Successes} / 失敗 {Failures}。"
            + "價格與掛售不受影響，只有「N 日成交數」與最後成交日期會是空的。",
            successes, failures);
    }

    /// <summary>
    /// 這段回應內容「看起來」是不是 JSON。先看 HTTP 狀態碼,再用這個守衛擋「狀態碼是 2xx 但內容不是 JSON」
    /// (快取層/代理塞回錯誤頁的情況),不拿非 JSON 去餵解析器——那會把「對方伺服器暫時掛掉」講成「解析失敗」。
    /// </summary>
    private static bool LooksLikeJson(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c) || c == '\uFEFF')
            {
                continue;
            }

            return c == '{' || c == '[';
        }

        return false;
    }

    /// <summary>
    /// 把回應內容截成一段能安全寫進 log 的短字串(單行、最多 120 字)。
    /// 這是「三種失敗分得開」的關鍵:沒有它就只知道解析失敗,不知道對方到底回了什麼。
    /// </summary>
    private static string Snippet(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "(空白回應)";
        }

        var trimmed = value.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return trimmed.Length > 120 ? trimmed.Substring(0, 120) + "..." : trimmed;
    }

    private static bool IsResponseTooLarge(HttpRequestException ex)
    {
        return ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded;
    }

    private void ReportResponseTooLarge(string what, string worldName, int itemCount)
    {
        Logger.LogWarning(
            "universalis 的{What}回應超過 {LimitMb} MB 上限(世界「{WorldName}」,{Count} 筆),已放棄這次回應,不重試。",
            what, MaxResponseBytes / (1024 * 1024), worldName, itemCount);
    }

    private static string DescribeStatus(HttpStatusCode? statusCode)
    {
        return statusCode == null ? "連線失敗或逾時" : $"HTTP {(int)statusCode.Value}";
    }

    private static async Task<string> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(token);
        }
        catch (Exception)
        {
            // 只是為了寫進 log 的診斷字串,讀不到就算了,不要因此把整批請求變成別的錯誤。
            return string.Empty;
        }
    }


    public async Task RetrieveMarketBoardPrices(IEnumerable<uint> itemIds, uint worldId, CancellationToken token,uint attempt = 0)
    {
        var itemIdList = itemIds.ToList();

        if (itemIdList.Count == 0)
        {
            return;
        }

        if (token.IsCancellationRequested)
        {
            ReleaseQueued(itemIdList.Count);
            return;
        }

        // universalis 認不得的世界(以及 worldId 0)不送出請求。即使有人直接呼叫這個
        // 公開方法繞過 QueuePriceCheck 也一樣。
        if (!_universalisAvailability.IsWorldSupported(worldId))
        {
            ReleaseQueued(itemIdList.Count);
            return;
        }

        // 退避中：不送請求，記下來等退避結束整批送（不逐批寫 log，免得洗版）。
        if (InWorldBackoff(worldId, DateTime.Now, out var backoffUntil))
        {
            Defer(worldId, backoffUntil, itemIdList, null, null);
            ReleaseQueued(itemIdList.Count);
            return;
        }

        if (AllBackground(itemIdList, worldId) && InSharedPause(worldId, itemIdList.Count, out var sharedUntil))
        {
            Defer(worldId, sharedUntil, itemIdList, null, null);
            ReleaseQueued(itemIdList.Count);
            return;
        }

        // 到期的 429 重試在暫停結束那一刻才排回，不會走進這裡。
        if (InRateLimitPause(out var rateLimitUntil))
        {
            Defer(worldId, rateLimitUntil, itemIdList, null, null);
            ReleaseQueued(itemIdList.Count);
            return;
        }

        if (attempt >= MaxRetries)
        {
            ReleaseQueued(itemIdList.Count);
            Abandon(itemIdList, worldId, false);
            Logger.LogError(
                "universalis 查價已重試 {MaxRetries} 次仍未成功,放棄這批 {Count} 筆道具(世界 id {WorldId})。",
                MaxRetries, itemIdList.Count, worldId);
            return;
        }

        string worldName;
        if (!_worldNames.ContainsKey(worldId))
        {
            var world = _worldSheet.GetRowOrDefault(worldId);
            if (world == null)
            {
                ReleaseQueued(itemIdList.Count);
                Abandon(itemIdList, worldId, true);
                return;
            }

            _worldNames[worldId] = world.Value.Name.ExtractText();
        }
        worldName = _worldNames[worldId];

        // 超過一批的上限就先拆開再送；拆批不算重試次數。
        if (itemIdList.Count > MaxBatchSize)
        {
            foreach (var chunk in itemIdList.Chunk(MaxBatchSize))
            {
                await RetrieveMarketBoardPrices(chunk, worldId, token, attempt);
            }

            return;
        }

        var itemIdsString = String.Join(",", itemIdList.Select(c => c.ToString()).ToArray());
        Logger.LogTrace("Sending request for items {ItemIds} to universalis API.", itemIdsString);

        // 🔴 entries=0 不能拿掉(拿掉就會回到大量 504),而且成本是二元的:對方只要被要求
        //    附成交歷史就得去算,算的成本與要幾筆無關(entries=5 與 entries=20
        //    一樣慢),而 listings 只影響回應大小、不影響耗時。
        //    成交歷史改由 MergeRecentHistoryAsync 打專用端點取得。
        string url =
            $"https://universalis.app/api/v2/{worldId}/{itemIdsString}?listings=20&entries=0";
        try
        {
            Interlocked.Increment(ref _requestsSent);
            var response = await HttpClient.GetAsync(url, token);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                // ② 被限流。這是暫時性的,而且對方明確告訴我們「慢一點」。
                Logger.LogWarning(
                    "universalis 回報請求過於頻繁(HTTP 429),等一分鐘後重試這批 {Count} 筆。若你同時開著多個會查市場的外掛,這是最常見的原因。",
                    itemIdList.Count);
                TooManyRequests = true;
                LastFailure = DateTime.Now;
                ReportHubFailure(response.StatusCode, RetryAfterSeconds(response));
                ScheduleRetry(itemIdList, worldId, attempt + 1, MarkRateLimited());
                return;
            }

            TooManyRequests = false;

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // ① 這批道具沒有資料。universalis 對「這批道具它一個都不認得」也回 404
                // (不可交易的道具就會這樣),世界本身不一定有問題,所以這裡不動世界的
                // 可用性判定。這不是暫時性錯誤,重試不會變好,所以不進退避重試、也不印
                // 紅字,每個世界只寫一次 Information。
                if (_notFoundLoggedWorlds.TryAdd(worldId, default))
                {
                    Logger.LogInformation(
                        "universalis 對世界「{WorldName}」(id {WorldId})的查價回了 404(通常是該批道具不可交易或它不認得),已跳過,不重試。",
                        worldName, worldId);
                }

                ReleaseQueued(itemIdList.Count);
                Abandon(itemIdList, worldId, true);
                return;
            }

            if (!response.IsSuccessStatusCode)
            {
                // 🔴 這一段不能省:除了 429 與 404 以外的任何狀態碼(500/502/504/
                //    520/524/400/403…)沒攔下來就會被當成正常回應,內容直接餵進 JSON 解析器。
                var errorBody = await SafeReadBodyAsync(response, token);
                HandleFailedRequest(itemIdList, worldId, worldName, response.StatusCode, errorBody,
                    url.Length, attempt);
                return;
            }

            var value = await response.Content.ReadAsStringAsync(token);

            if (!LooksLikeJson(value))
            {
                // 狀態碼是 2xx 但內容不是 JSON:當成對方那側的暫時性問題(不傳 2xx 狀態碼,否則被分到「請求形狀不對」),不要餵解析器。
                HandleFailedRequest(itemIdList, worldId, worldName, null, value,
                    url.Length, attempt, $"HTTP {(int)response.StatusCode} 但內容不是 JSON");
                return;
            }

            List<PricingAPIResponse> pricings;
            if (itemIdList.Count == 1)
            {
                PricingAPIResponse? apiListing = JsonConvert.DeserializeObject<PricingAPIResponse>(value);

                if (apiListing == null)
                {
                    ReportUnexpectedShape(worldName, itemIdList.Count, value);
                    ReleaseQueued(itemIdList.Count);
                    Abandon(itemIdList, worldId, true);
                    return;
                }

                pricings = new List<PricingAPIResponse> { apiListing };
            }
            else
            {
                MultiRequest? multiRequest = JsonConvert.DeserializeObject<MultiRequest>(value);
                if (multiRequest?.items == null)
                {
                    ReportUnexpectedShape(worldName, itemIdList.Count, value);
                    ReleaseQueued(itemIdList.Count);
                    Abandon(itemIdList, worldId, true);
                    return;
                }

                pricings = multiRequest.items.Select(c => c.Value).ToList();
            }

            // 回應裡缺席的道具（對方認不得）不會有 ItemPriceRetrieved。
            if (pricings.Count < itemIdList.Count)
            {
                var returned = new HashSet<uint>(pricings.Select(p => p.itemID));
                Abandon(itemIdList.Where(id => !returned.Contains(id)), worldId, true);
            }

            // 成交歷史是第二個請求。拿不到不影響價格,所以刻意放在算 MarketPricing
            // 之前、而且自己吞掉所有失敗。
            var historyUploadTimes = await MergeRecentHistoryAsync(pricings, itemIdsString, itemIdList.Count,
                worldId, worldName, token);

            var fetchedAt = DateTime.Now;
            var windowDays = _hostedUniversalisConfiguration.SaleHistoryLimit;
            foreach (var item in pricings)
            {
                var listing = MarketPricing.FromApi(item, worldId, windowDays, fetchedAt);
                listing.HistoryUnavailable = historyUploadTimes == null;
                RecordBaseline(item, worldId, historyUploadTimes, fetchedAt, windowDays);
                _ = _framework.RunOnFrameworkThread(() =>
                    ItemPriceRetrieved?.Invoke(item.itemID, worldId, listing));
            }

            ReportSuccess(worldId, worldName, itemIdList, pricings, historyUploadTimes);
            ReleaseQueued(itemIdList.Count);
            SaveBaselines(false);
        }
        catch (OperationCanceledException ex)
        {
            if (token.IsCancellationRequested)
            {
                // 外掛關閉/登出。不是錯誤。
                ReleaseQueued(itemIdList.Count);
            }
            else
            {
                // token 沒被取消的 TaskCanceledException(OperationCanceledException 的子類)
                // 就是 HttpClient 自己的逾時。當成暫時性錯誤處理。
                HandleFailedRequest(itemIdList, worldId, worldName, null, ex.Message, url.Length,
                    attempt);
            }
        }
        catch (HttpRequestException ex) when (IsResponseTooLarge(ex))
        {
            // 重試同一批只會再拿到同樣大的回應，所以和解析失敗一樣直接放掉。
            ReportResponseTooLarge("查價", worldName, itemIdList.Count);
            LastFailure = DateTime.Now;
            ReleaseQueued(itemIdList.Count);
            Abandon(itemIdList, worldId, false);
        }
        catch (HttpRequestException ex)
        {
            // 斷網、DNS、TLS、連線被中斷。
            HandleFailedRequest(itemIdList, worldId, worldName, ex.StatusCode, ex.Message, url.Length,
                attempt);
        }
        catch (JsonReaderException ex)
        {
            // 保險:LooksLikeJson 放行了但內容還是壞的。重試同一批只會拿到同一包壞資料,
            // 所以這裡不退避也不重試,直接放掉。
            Logger.LogError(ex,
                "universalis 的回應以 JSON 開頭但解析失敗(世界「{WorldName}」,{Count} 筆),已跳過這批,不重試。",
                worldName, itemIdList.Count);
            LastFailure = DateTime.Now;
            ReleaseQueued(itemIdList.Count);
            Abandon(itemIdList, worldId, false);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex,
                "universalis 查價發生未預期的例外(世界「{WorldName}」,{Count} 筆)。",
                worldName, itemIdList.Count);
            LastFailure = DateTime.Now;
            ReleaseQueued(itemIdList.Count);
            Abandon(itemIdList, worldId, false);
        }
    }

    /// <summary>
    /// 一次失敗的請求該怎麼處理。這裡是「三種失敗分得開」的分岔點:
    ///   ② 暫時性(5xx / 408 / 連線失敗)→ 近期失敗夠多就整個世界退避；零星的照同一批指數退避重試。
    ///   ③ 請求形狀不對(其餘 4xx)→ 寫一則帶狀態碼與回應內容的 Error,不重試。
    /// (① 沒有資料 = 404,在呼叫端就先處理掉了,不會走到這裡。)
    /// </summary>
    private void HandleFailedRequest(
        List<uint> itemIdList,
        uint worldId,
        string worldName,
        HttpStatusCode? statusCode,
        string? body,
        int urlLength,
        uint attempt,
        string? statusTextOverride = null)
    {
        LastFailure = DateTime.Now;
        var statusText = statusTextOverride ?? DescribeStatus(statusCode);

        if (!IsTransientStatus(statusCode))
        {
            // ③ 請求本身就不對。退避重試只會用同樣的錯誤形狀再撞一次,所以不重試,
            //    改成把足以歸因的資訊一次寫齊(狀態碼、道具筆數、網址長度、回應內容)。
            if (_badRequestLoggedWorlds.TryAdd((worldId, (int)statusCode!.Value), default))
            {
                Logger.LogError(
                    "universalis 拒絕了查價請求,而且不是暫時性錯誤:世界「{WorldName}」(id {WorldId}),{StatusText},這批 {Count} 筆道具,網址長度 {UrlLength}。不重試。對方回應:{Body}",
                    worldName, worldId, statusText, itemIdList.Count, urlLength, Snippet(body));
            }

            ReleaseQueued(itemIdList.Count);
            Abandon(itemIdList, worldId, true);
            return;
        }

        ReportHubFailure(statusCode);
        var streak = _worldFailureStreak.AddOrUpdate(worldId, 1, (_, previous) => previous + 1);

        // 第一次、以及每 10 次寫一則 Warning,中間的只寫 Debug ——
        // 每一次都寫的話,對方掛掉期間 log 會連續洗版。
        if (streak == 1 || streak % 10 == 0)
        {
            Logger.LogWarning(
                "universalis 暫時回不了資料:世界「{WorldName}」,{StatusText},這批 {Count} 筆道具,連續第 {Streak} 次。這是對方伺服器端的暫時性問題,不是你的設定有問題。對方回應:{Body}",
                worldName, statusText, itemIdList.Count, streak, Snippet(body));
        }
        else
        {
            Logger.LogDebug(
                "universalis 暫時回不了資料:世界「{WorldName}」,{StatusText},這批 {Count} 筆道具,連續第 {Streak} 次。對方回應:{Body}",
                worldName, statusText, itemIdList.Count, streak, Snippet(body));
        }

        // 近期失敗夠多（交錯成功也算）：整個世界退避，這批記下來等退避結束再送。
        if (RecordWorldFailure(worldId, worldName, statusText, out var backoffUntil))
        {
            Defer(worldId, backoffUntil, itemIdList, null, null);
            ReleaseQueued(itemIdList.Count);
            return;
        }

        // 零星失敗：指數退避(30 / 60 / 120 秒,不再往上)後重試同一批，不拆小批；等待不佔查價佇列。
        var backoffSeconds = 30 * (1 << (int)Math.Min(attempt, 2u));
        ScheduleRetry(itemIdList, worldId, attempt + 1, DateTime.Now.AddSeconds(backoffSeconds));
    }

    private void ReportUnexpectedShape(string worldName, int count, string value)
    {
        Logger.LogError(
            "universalis 回了一段合法 JSON,但欄位結構不是預期的形狀(世界「{WorldName}」,{Count} 筆),已跳過這批。對方回應:{Body}",
            worldName, count, Snippet(value));
        LastFailure = DateTime.Now;
    }

    /// <summary>
    /// 查價成功。這裡刻意讓「成功」在 log 上也看得見——只有失敗會留下痕跡的話,
    /// 使用者回報「查價壞了」時完全分不出「一直在失敗」與「根本沒送出請求」。
    /// </summary>
    /// <param name="historyUploadTimes">同一批成交紀錄回應的上傳時間；請求失敗時為 null。</param>
    private void ReportSuccess(uint worldId, string worldName, List<uint> itemIds,
        List<PricingAPIResponse> pricings, Dictionary<uint, long?>? historyUploadTimes)
    {
        var count = itemIds.Count;
        LastFailure = null;
        RecordWorldSuccess(worldId);
        ReportHubSuccess(worldId);

        var uploadTimes = new Dictionary<uint, long?>(pricings.Count);
        foreach (var pricing in pricings)
        {
            uploadTimes[pricing.itemID] = pricing.lastUploadTime;
        }

        var backgroundItems = 0;
        var backgroundFromHistory = 0;
        var upload = new int[4];
        foreach (var itemId in itemIds)
        {
            uploadTimes.TryGetValue(itemId, out var shownTime);
            long? historyTime = null;
            historyUploadTimes?.TryGetValue(itemId, out historyTime);
            var uploadTime = UploadTimeFallback.Resolve(shownTime, historyTime, out var fromHistory);
            var outcome = _uploadTimes.Observe(itemId, worldId, uploadTime);
            if (_backgroundKeys.TryRemove((itemId, worldId), out _))
            {
                backgroundItems++;
                upload[(int)outcome]++;
                if (fromHistory)
                {
                    backgroundFromHistory++;
                }
            }
        }

        if (_worldFailureStreak.TryRemove(worldId, out var streak) && streak > 0)
        {
            Logger.LogInformation(
                "universalis 對世界「{WorldName}」的查價已恢復正常(先前連續失敗 {Streak} 次),這次取回 {Count} 筆。",
                worldName, streak, count);
        }
        else if (_successLoggedWorlds.TryAdd(worldId, default))
        {
            Logger.LogInformation(
                "universalis 對世界「{WorldName}」(id {WorldId})的查價成功,這次取回 {Count} 筆,之後每批上限 {BatchSize} 筆。",
                worldName, worldId, count, MaxBatchSize);
        }

        TallySuccess(worldName, count, backgroundItems, upload, backgroundFromHistory);
    }

    /// <param name="upload">背景項目的上傳時間比對結果，以 <see cref="UploadTimeTracker.Outcome"/> 為索引。</param>
    /// <param name="backgroundFromHistory">背景項目中上傳時間取自成交紀錄的筆數（已含在 <paramref name="upload"/> 裡）。</param>
    private void TallySuccess(string worldName, int count, int backgroundItems, int[] upload, int backgroundFromHistory)
    {
        var now = Environment.TickCount64;
        (string Main, string? Precheck, string? BaselineMiss)? summary = null;
        lock (_successTallyLock)
        {
            StartTallyWindow(now);
            _successTally.TryGetValue(worldName, out var tally);
            _successTally[worldName] = (tally.Batches + 1, tally.Items + count);
            _tallyBackgroundItems += backgroundItems;
            _tallyInterfaceItems += count - backgroundItems;
            _tallyUploadUnchanged += upload[(int)UploadTimeTracker.Outcome.Unchanged];
            _tallyUploadChanged += upload[(int)UploadTimeTracker.Outcome.Changed];
            _tallyUploadMissing += upload[(int)UploadTimeTracker.Outcome.NoValue];
            _tallyUploadNoBaseline += upload[(int)UploadTimeTracker.Outcome.NoBaseline];
            _tallyUploadFromHistory += backgroundFromHistory;
            if (backgroundItems == count)
            {
                _tallyBackgroundBatches++;
            }
            else if (backgroundItems == 0)
            {
                _tallyInterfaceBatches++;
            }
            else
            {
                _tallyMixedBatches++;
            }

            _tallySizeBuckets[SizeBucket(count)]++;
            if (now - _successTallyStartTicks >= (long)SuccessSummaryInterval.TotalMilliseconds)
            {
                summary = TakeSuccessSummary(now);
            }
        }

        WriteSummary(summary);
    }

    /// <summary>先問一批之後呼叫：只有先問、沒有完整抓取的時段也要照樣每 <see cref="SuccessSummaryInterval"/> 出彙總。</summary>
    private void TallyPrecheck()
    {
        var now = Environment.TickCount64;
        (string Main, string? Precheck, string? BaselineMiss)? summary = null;
        lock (_successTallyLock)
        {
            StartTallyWindow(now);
            if (now - _successTallyStartTicks >= (long)SuccessSummaryInterval.TotalMilliseconds)
            {
                summary = TakeSuccessSummary(now);
            }
        }

        WriteSummary(summary);
    }

    /// <summary>呼叫端持有 <see cref="_successTallyLock"/>。</summary>
    private void StartTallyWindow(long now)
    {
        if (!_tallyWindowOpen)
        {
            _tallyWindowOpen = true;
            _successTallyStartTicks = now;
        }
    }

    private bool _tallyWindowOpen;

    private void WriteSummary((string Main, string? Precheck, string? BaselineMiss)? summary)
    {
        if (summary is not { } s)
        {
            return;
        }

        Logger.LogInformation("{Summary}", s.Main);
        if (s.Precheck != null)
        {
            Logger.LogInformation("{Summary}", s.Precheck);
        }

        if (s.BaselineMiss != null)
        {
            Logger.LogInformation("{Summary}", s.BaselineMiss);
        }
    }

    /// <summary>彙總行的批次分佈：1-9、10-24、25-49、50。</summary>
    private static int SizeBucket(int count)
    {
        if (count < 10)
        {
            return 0;
        }

        if (count < 25)
        {
            return 1;
        }

        return count < 50 ? 2 : 3;
    }

    private void FlushSuccessTally()
    {
        (string Main, string? Precheck, string? BaselineMiss)? summary;
        lock (_successTallyLock)
        {
            summary = TakeSuccessSummary(Environment.TickCount64);
        }

        WriteSummary(summary);
    }

    /// <summary>
    /// 呼叫端持有 <see cref="_successTallyLock"/>。沒有累計時回 null。
    /// 第二行是背景更新先問上傳時間的去向；這段時間沒有先問也沒有跳過時為 null。
    /// </summary>
    private (string Main, string? Precheck, string? BaselineMiss)? TakeSuccessSummary(long now)
    {
        var precheck = TakePrecheckSummary();
        if (_successTally.Count == 0 && precheck == null)
        {
            return null;
        }

        _tallyWindowOpen = false;
        var batches = _successTally.Values.Sum(t => t.Batches);
        var items = _successTally.Values.Sum(t => t.Items);
        var worlds = _successTally.Count == 0
            ? "沒有完整抓取"
            : string.Join("、", _successTally.Select(kv => $"「{kv.Key}」{kv.Value.Batches} 批 {kv.Value.Items} 筆"));
        var minutes = Math.Max(1, (int)Math.Round((now - _successTallyStartTicks) / 60000.0));
        var b = _tallySizeBuckets;
        var summary =
            $"universalis 查價成功彙總(約 {minutes} 分鐘內):共 {batches} 批 {items} 筆;{worlds}。"
            + $"來源:背景更新 {_tallyBackgroundItems} 筆、介面 {_tallyInterfaceItems} 筆"
            + $"(批次 背景 {_tallyBackgroundBatches}／介面 {_tallyInterfaceBatches}／混合 {_tallyMixedBatches});"
            + $"背景更新的上傳時間 沒變 {_tallyUploadUnchanged}／有變 {_tallyUploadChanged}／沒有值 {_tallyUploadMissing + _tallyUploadNoBaseline}"
            + $"(回應沒有時間 {_tallyUploadMissing}、本次載入首次查到 {_tallyUploadNoBaseline});"
            + $"每批筆數 1-9:{b[0]}、10-24:{b[1]}、25-49:{b[2]}、50:{b[3]};"
            + $"自上次彙總以來送出請求 {Interlocked.Exchange(ref _requestsSent, 0)} 次(含失敗與成交紀錄)。"
            + $"背景更新的上傳時間有 {_tallyUploadFromHistory} 筆從成交紀錄補上(已計入上面的沒變／有變／首次查到)。"
            + AbandonedSummary();
        _successTally.Clear();
        _tallyBackgroundItems = _tallyInterfaceItems = 0;
        _tallyBackgroundBatches = _tallyInterfaceBatches = _tallyMixedBatches = 0;
        _tallyUploadUnchanged = _tallyUploadChanged = _tallyUploadMissing = _tallyUploadNoBaseline = 0;
        _tallyUploadFromHistory = 0;
        Array.Clear(b);
        return (summary, precheck, TakeBaselineMissSummary());
    }

    private string AbandonedSummary()
    {
        var noData = Interlocked.Exchange(ref _abandonedNoData, 0);
        var transient = Interlocked.Exchange(ref _abandonedTransient, 0);
        return noData + transient == 0
            ? string.Empty
            : $"放棄 {noData + transient} 件(確定沒資料 {noData}、暫時性 {transient};快取暫停重排一段時間再試)。";
    }

    private string? TakePrecheckSummary()
    {
        var batches = Interlocked.Exchange(ref _pcBatches, 0);
        var items = Interlocked.Exchange(ref _pcItems, 0);
        var unchanged = Interlocked.Exchange(ref _pcUnchanged, 0);
        var changed = Interlocked.Exchange(ref _pcChanged, 0);
        var failed = Interlocked.Exchange(ref _pcFailed, 0);
        var missing = Interlocked.Exchange(ref _pcMissing, 0);
        var window = Interlocked.Exchange(ref _pcWindow, 0);
        var rateLimited = Interlocked.Exchange(ref _pcRateLimited, 0);
        var noBaseline = Interlocked.Exchange(ref _skipNoBaseline, 0);
        var mismatch = Interlocked.Exchange(ref _skipMismatch, 0);
        var stale = Interlocked.Exchange(ref _skipStale, 0);
        var skipWindow = Interlocked.Exchange(ref _skipWindow, 0);
        var throttled = Interlocked.Exchange(ref _skipThrottled, 0);
        var small = Interlocked.Exchange(ref _skipSmall, 0);
        var noTime = Interlocked.Exchange(ref _skipNoTime, 0);
        var skipped = noBaseline + mismatch + stale + skipWindow + throttled + small + noTime;
        var missingByWorld = TakeMissingByWorld();
        var published = Interlocked.Exchange(ref _hubPublished, 0);
        var sharedDeferred = Interlocked.Exchange(ref _sharedPauseDeferred, 0);
        if (batches == 0 && skipped == 0 && published == 0 && sharedDeferred == 0)
        {
            return null;
        }

        return $"universalis 背景更新先問上傳時間(同一段時間;請求已計入上一行):先問 {batches} 批 {items} 件,"
               + $"沒變略過 {unchanged} 件、有變完整抓取 {changed} 件、退回完整抓取 {failed + missing + window} 件"
               + $"(先問失敗 {failed}、回應沒有時間 {missing}{missingByWorld}、成交紀錄窗算不出 {window})"
               + (rateLimited > 0 ? $"、先問遇 429 延後一分鐘完整抓取 {rateLimited} 件;" : ";")
               + $"沒先問直接完整抓取 {skipped} 件(沒有基準 {noBaseline}、基準與快取不符 {mismatch}、基準過舊 {stale}、"
               + $"成交紀錄窗算不出 {skipWindow}、冷卻或額度不足 {throttled}、湊不滿 {MinPrecheckBatch} 件 {small}、"
               + $"本場先問過回應沒有時間 {noTime});"
               + $"基準 {_baselines.Count} 筆、本場不再先問 {_precheckExcluded.Count} 件、額度 {_precheckBudget.Credit:0.0}"
               + $"(回應沒有時間的先問成本還可免記 {_precheckBudget.FreeLearningLeft:0.0} 次);"
               + $"先問回應發布到 TCToolbox {published} 批、因 TCToolbox 回報 universalis 不穩延後背景更新 {sharedDeferred} 件。";
    }

    /// <summary>取走 <see cref="_pcMissingByWorld"/>，格式「[依世界:「甲」3、「乙」1]」；沒有時回空字串。</summary>
    private string TakeMissingByWorld()
    {
        if (_pcMissingByWorld.IsEmpty)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        foreach (var key in _pcMissingByWorld.Keys)
        {
            if (_pcMissingByWorld.TryRemove(key, out var n))
            {
                parts.Add($"「{key}」{n}");
            }
        }

        return parts.Count == 0 ? string.Empty : $"[依世界:{string.Join("、", parts)}]";
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _framework.Update -= FrameworkOnUpdate;
        }
    }

    public sealed override void Dispose()
    {
        Dispose(true);
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// universalis /api/v2/worlds 的一筆世界。欄位名刻意照 API 的小寫拼法,與這個資料夾裡
/// 其他的 API 回應型別(PricingAPIResponse 等)一致。
/// </summary>
public class UniversalisWorld
{
    public uint id { get; set; }

    public string? name { get; set; }
}
