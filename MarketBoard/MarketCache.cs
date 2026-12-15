using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AllaganLib.GameSheets.Sheets;
using AllaganLib.Shared.Interfaces;
using AllaganLib.Shared.Services;
using CriticalCommonLib.Helpers;
using CriticalCommonLib.Interfaces;
using CriticalCommonLib.Services.Mediator;
using DalaMock.Host.Mediator;
using Dalamud.Plugin.Services;
using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using LuminaSupplemental.Excel.Model;
using LuminaSupplemental.Excel.Services;
using Microsoft.Extensions.Hosting;

namespace CriticalCommonLib.MarketBoard
{
    using Dalamud.Plugin;

    public class MarketCacheConfiguration
    {
        public bool AutoRequest { get; set; }
        public int CacheMaxAgeHours { get; set; } = 24;
    }

    public class MarketCache : BackgroundService, IMarketCache
    {
        private readonly IUniversalis _universalis;
        private readonly MediatorService? _mediator;
        private readonly MarketCacheConfiguration _marketCacheConfiguration;
        private readonly ExcelSheet<World> _worldSheet;
        private readonly IPluginLog _pluginLog;
        private readonly GameData _gameData;
        private readonly ExcelSheet<Item> _itemSheet;
        private readonly ConcurrentDictionary<(uint,uint), byte> _requestedItems = new();
        private ConcurrentDictionary<(uint, uint), MarketPricing> _marketBoardCache = new();
        private readonly Stopwatch _automaticSaveTimer = new();
        private readonly string? _cacheStorageLocation;
        private readonly BackgroundTaskQueue _saveQueue;
        private readonly UniversalisAvailability _universalisAvailability;
        private readonly MarketableItemFilter _marketable;

        public int AutomaticSaveTime { get; set; } = 120;

        /// <summary>
        /// 目前是否還有任何世界查得到 universalis 資料。判定細節在 UniversalisAvailability:
        /// 預設樂觀為 true,只有不在 universalis 世界清單裡的世界才會被排除。不按客戶端
        /// 語言一刀切——universalis 收得到台服(繁中服)8 個世界的資料。
        /// </summary>
        public bool MarketDataAvailable => _universalisAvailability.MarketDataAvailable;

        public MarketCache(IUniversalis universalis, MediatorService? mediator, IDalamudPluginInterface pluginInterfaceService, MarketCacheConfiguration marketCacheConfiguration, BackgroundTaskQueue.Factory queueFactory, ExcelSheet<World> worldSheet, IPluginLog pluginLog, GameData gameData, ExcelSheet<Item> itemSheet, UniversalisAvailability universalisAvailability)
        {
            _universalisAvailability = universalisAvailability;
            _saveQueue = queueFactory.Invoke("Market Cache", 1);
            _universalis = universalis;
            _mediator = mediator;
            _marketCacheConfiguration = marketCacheConfiguration;
            _worldSheet = worldSheet;
            _pluginLog = pluginLog;
            _gameData = gameData;
            _itemSheet = itemSheet;
            _marketable = new MarketableItemFilter(id =>
                itemSheet.GetRowOrDefault(id) is { } row ? (row.IsUntradable, row.ItemSearchCategory.RowId) : null);
            _cacheStorageLocation = Path.Join(pluginInterfaceService.ConfigDirectory.FullName, "market_cache.csv");
            var loadTimer = LoadTimer.Start();
            LoadExistingCache();
            LoadDiag.Record("市場價格快取", loadTimer);
            _universalis.ItemPriceRetrieved += UniversalisOnItemPriceRetrieved;
            _universalis.ItemPriceConfirmed += UniversalisOnItemPriceConfirmed;
            _universalis.ItemPriceAbandoned += UniversalisOnItemPriceAbandoned;
        }

        /// <summary>
        /// 查價放棄的（道具, 世界）→ 到期時刻（Environment.TickCount64）。到期前不自動重排（強制查價不受限），
        /// 沒有快取的顯示成沒有資料而不是「載入中」；查價成功就清掉。
        /// 不能只把它從 <see cref="_requestedItems"/> 拿掉：表格每幀都會再排，對方沒資料的道具就變成每 5 秒一次請求。
        /// </summary>
        private readonly ConcurrentDictionary<(uint, uint), long> _holdUntil = new();

        private static readonly TimeSpan TransientHold = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan MaxNoDataHold = TimeSpan.FromHours(3);

        /// <summary>確定沒資料的暫停：最多 3 小時，且不超過背景更新年限的一半（之後上傳的新資料不會被擋太久）。</summary>
        private TimeSpan NoDataHold
        {
            get
            {
                var half = TimeSpan.FromHours(Math.Max(1, _marketCacheConfiguration.CacheMaxAgeHours) / 2.0);
                return half < MaxNoDataHold ? half : MaxNoDataHold;
            }
        }

        private void UniversalisOnItemPriceAbandoned(IReadOnlyList<uint> itemIds, uint worldId, bool noData)
        {
            var until = Environment.TickCount64 + (long)(noData ? NoDataHold : TransientHold).TotalMilliseconds;
            foreach (var itemId in itemIds)
            {
                _holdUntil[(itemId, worldId)] = until;
                _requestedItems.TryRemove((itemId, worldId), out _);
            }
        }

        private bool OnHold(uint itemId, uint worldId)
        {
            if (!_holdUntil.TryGetValue((itemId, worldId), out var until))
            {
                return false;
            }

            if (Environment.TickCount64 < until)
            {
                return true;
            }

            _holdUntil.TryRemove(new KeyValuePair<(uint, uint), long>((itemId, worldId), until));
            return false;
        }

        private bool _disposed;
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // 停用外掛或關閉遊戲時 stoppingToken 被取消是正常收工，刻意吞掉不記成錯誤。
            try
            {
                await BackgroundProcessing(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
        }

        private async Task BackgroundProcessing(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var workItem =
                    await _saveQueue.DequeueAsync(stoppingToken);

                try
                {
                    await workItem(stoppingToken);
                }
                catch (Exception ex)
                {
                    _pluginLog.Error(ex,
                        "Error occurred executing {WorkItem}.", nameof(workItem));
                }
            }
        }

        public override void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
            base.Dispose();
        }

        protected virtual void Dispose(bool disposing)
        {
            if(!_disposed && disposing)
            {
                _universalis.ItemPriceRetrieved -= UniversalisOnItemPriceRetrieved;
                _universalis.ItemPriceConfirmed -= UniversalisOnItemPriceConfirmed;
                _universalis.ItemPriceAbandoned -= UniversalisOnItemPriceAbandoned;
            }
            _disposed = true;
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            _pluginLog.Verbose("Stopping service {type} ({this})", GetType().Name, this);
            _pluginLog.Verbose("Market cache save queue is ending.");
            SaveCacheFile();
            await base.StopAsync(cancellationToken);
            _pluginLog.Verbose("Stopped service {type} ({this})", GetType().Name, this);
        }


        private void UniversalisOnItemPriceRetrieved(uint itemId, uint worldId, MarketPricing marketPricing)
        {
            UpdateEntry(itemId, worldId, marketPricing);
        }

        // 快取那筆在等待期間被別的查價換掉（LastUpdate 不同）就不動它：那筆已經是新的。
        private void UniversalisOnItemPriceConfirmed(uint itemId, uint worldId, DateTime expectedLastUpdate, DateTime newLastUpdate, int saleCount)
        {
            if (_marketBoardCache.TryGetValue((itemId, worldId), out var current) && current.LastUpdate == expectedLastUpdate)
            {
                UpdateEntry(itemId, worldId, current.WithConfirmation(newLastUpdate, saleCount));
                return;
            }

            _requestedItems.TryRemove((itemId, worldId), out _);
        }

        public void LoadExistingCache()
        {
            if (_cacheStorageLocation == null)
            {
                throw new Exception("Cache not initialised yet.");
            }
            try
            {
                var cacheFile = new FileInfo(_cacheStorageLocation);
                if (cacheFile.Exists)
                {
                    var loadedCache = LoadCsv<MarketPricing>(cacheFile.FullName, "Market Cache");
                    foreach (var item in loadedCache)
                    {
                        _marketBoardCache[(item.ItemId, item.WorldId)] = item;
                    }
                }
            }
            catch (Exception e)
            {
                _pluginLog.Error("Error while parsing saved universalis data, " + e.Message);
            }
        }

        private List<T> LoadCsv<T>(string fileName, string title) where T : ICsv, new()
        {
            try
            {
                var lines = CsvLoader.LoadCsv<T>(fileName, false, out var failedLines, out var _, _gameData, _gameData.Options.DefaultExcelLanguage);
                if (failedLines.Count != 0)
                {
                    foreach (var failedLine in failedLines)
                    {
                        _pluginLog.Error("Failed to load line from " + title + ": " + failedLine);
                    }
                }
                return lines;
            }
            catch (Exception e)
            {
                _pluginLog.Error("Failed to load " + title);
                _pluginLog.Error(e.Message);
            }

            return new List<T>();
        }

        public void ClearCache()
        {
            _marketBoardCache = new ConcurrentDictionary<(uint, uint), MarketPricing>();
        }

        private void SaveAsync()
        {
            _saveQueue.QueueBackgroundWorkItemAsync(token => Task.Run(SaveCacheFile, token));
        }

        public void SaveCache(bool forceSave = false)
        {
            if (_cacheStorageLocation == null)
            {
                throw new Exception("Cache not initialised yet.");
            }
            if (!forceSave && (_automaticSaveTimer.IsRunning && _automaticSaveTimer.Elapsed < TimeSpan.FromSeconds(AutomaticSaveTime)))
            {
                return;
            }

            if (!_automaticSaveTimer.IsRunning)
            {
                _automaticSaveTimer.Start();
            }

            _pluginLog.Verbose("Saving MarketCache");
            SaveAsync();

            _automaticSaveTimer.Restart();
        }

        private void SaveCacheFile()
        {
            if (_cacheStorageLocation != null)
            {
                try
                {
                    var error = CsvRowWriter.ToCsvRawAtomic(_marketBoardCache.Values.ToList(), _cacheStorageLocation);
                    if (error != null)
                    {
                        _pluginLog.Debug(error, messageTemplate: "Failed to save MarketCache.");
                    }
                }
                catch (Exception e)
                {
                    _pluginLog.Debug(e, messageTemplate: "Failed to save MarketCache.");
                }
            }
        }

        public MarketPricing? GetPricing(uint itemId, uint worldId, bool forceCheck)
        {
            GetPricing(itemId, worldId, false, forceCheck, out var pricing);
            return pricing;
        }

        public List<MarketPricing> GetPricing(uint itemId, List<uint> worldIds, bool forceCheck)
        {
            var keys = worldIds.Select(c => (itemId, c)).ToList();
            var prices = new List<MarketPricing>();
            foreach (var key in keys)
            {
                if (_marketBoardCache.ContainsKey(key))
                {
                    prices.Add(_marketBoardCache[key]);
                }
            }

            return prices;

        }

        private List<uint>? _worldIds;

        public List<MarketPricing> GetPricing(uint itemId, bool forceCheck)
        {
            if (_worldIds == null)
            {
                // 台服(陸行鳥 DataCenter=151)現役 8 個世界(RowId 4028-4035)的官方 IsPublic
                // 全部是 False。這個 overload 目前沒有呼叫點,但保留這個放行,
                // 以免未來有人接上這個 overload 卻在台服拿到空的世界清單。
                _worldIds = _worldSheet.Where(c => c.IsPublic || (c.RowId >= 4028 && c.RowId <= 4035)).Select(c => c.RowId).ToList();
            }

            return GetPricing(itemId, _worldIds, forceCheck);
        }

        public ConcurrentDictionary<(uint, uint), MarketPricing> CachedPricing => _marketBoardCache;

        public MarketCachePricingResult GetPricing(uint itemId, uint worldId, bool ignoreCache, bool forceCheck, out MarketPricing? marketPricing)
        {
            return GetPricing(itemId, worldId, ignoreCache, forceCheck, false, out marketPricing);
        }

        public MarketCachePricingResult QueueBackgroundRefresh(uint itemId, uint worldId)
        {
            return GetPricing(itemId, worldId, true, false, true, out _);
        }

        private MarketCachePricingResult GetPricing(uint itemId, uint worldId, bool ignoreCache, bool forceCheck, bool backgroundRefresh, out MarketPricing? marketPricing)
        {
            //Untradable
            if (_itemSheet.GetRowOrDefault(itemId)?.IsUntradable ?? true)
            {
                marketPricing = new MarketPricing();
                return MarketCachePricingResult.Untradable;
            }

            //Pricing available
            if (!ignoreCache && _marketBoardCache.ContainsKey((itemId,worldId)) && !forceCheck)
            {
                marketPricing = _marketBoardCache[(itemId, worldId)];
                return MarketCachePricingResult.Successful;
            }

            //universalis 認不得這個世界(或還沒登入、worldId 為 0):已經存在的快取(上面那段)
            //照樣給,但不再排任何新的查價。回傳 Disabled 而不是 NoPricing,是為了讓顯示端拿到
            //null 而畫成「沒有資料」,不要畫成 0。
            if (!_universalisAvailability.IsWorldSupported(worldId))
            {
                marketPricing = null;
                return MarketCachePricingResult.Disabled;
            }

            //No pricing available
            // 自動下載關著、快取沒有：回 null（不知道），不給均價 0 的空物件，顯示端照 NoPricing 畫成未查價。
            if (!_marketCacheConfiguration.AutoRequest && !forceCheck)
            {
                marketPricing = null;
                return MarketCachePricingResult.NoPricing;
            }

            marketPricing = null;

            // 可交易但不能上市場：不排查價。pricing 維持 null，顯示與改前（永遠排著）相同。
            if (!_marketable.IsMarketable(itemId))
            {
                return MarketCachePricingResult.Untradable;
            }

            if (!forceCheck && OnHold(itemId, worldId))
            {
                return MarketCachePricingResult.NoPricing;
            }

            //Pricing queued
            if (forceCheck || !_requestedItems.ContainsKey((itemId, worldId)))
            {
                _requestedItems.TryAdd((itemId, worldId), default);
                if (backgroundRefresh && !forceCheck && _marketBoardCache.TryGetValue((itemId, worldId), out var cached))
                {
                    _universalis.QueueBackgroundRefresh(itemId, worldId, cached.LastUpdate);
                }
                else
                {
                    _universalis.QueuePriceCheck(itemId, worldId, backgroundRefresh);
                }

                return MarketCachePricingResult.Queued;
            }

            if (_requestedItems.ContainsKey((itemId, worldId)))
            {
                return MarketCachePricingResult.AlreadyQueued;
            }

            return MarketCachePricingResult.Disabled;
        }

        public bool RequestCheck(uint itemId, uint worldId, bool forceCheck)
        {
            //universalis 認不得這個世界(或還沒登入、worldId 為 0):沒有可查的線上資料來源,
            //直接回報請求不成立。
            if (!_universalisAvailability.IsWorldSupported(worldId))
            {
                return false;
            }

            // 不可交易、不能上市場：universalis 不會有價格，不排也不記成「已請求」。
            if (!_marketable.IsMarketable(itemId))
            {
                return false;
            }

            if (!forceCheck && OnHold(itemId, worldId))
            {
                return false;
            }
            //Allow the check if a force check is requested, or if we haven't requested in the item since we last retrieved it
            if(!_requestedItems.ContainsKey((itemId, worldId)) || forceCheck)
            {
                if (!_marketBoardCache.ContainsKey((itemId, worldId)) || _marketBoardCache[(itemId, worldId)].listings == null || forceCheck)
                {
                    _requestedItems.TryAdd((itemId, worldId), default);
                    _universalis.QueuePriceCheck(itemId, worldId);
                }
                return true;

            }
            return false;
        }

        // 不看 listings：market_cache.csv 不存 listings，看它的話每次載入後持有的道具全部會被重抓一次。
        public bool RequestCheckIfMissing(uint itemId, uint worldId)
        {
            if (_marketBoardCache.ContainsKey((itemId, worldId)))
            {
                return false;
            }

            return RequestCheck(itemId, worldId, false);
        }

        public void RequestCheck(List<uint> itemIds, List<uint> worldIds, bool forceCheck)
        {
            foreach (var itemId in itemIds)
            {
                foreach (var worldId in worldIds)
                {
                    RequestCheck(itemId, worldId, forceCheck);
                }
            }
        }

        public void RequestCheck(List<uint> itemIds, uint worldId, bool forceCheck)
        {
            foreach (var itemId in itemIds)
            {
                RequestCheck(itemId, worldId, forceCheck);
            }
        }

        public void RequestCheck(uint itemId, List<uint> worldIds, bool forceCheck)
        {
            foreach (var worldId in worldIds)
            {
                RequestCheck(itemId, worldId, forceCheck);
            }
        }

        internal void UpdateEntry(uint itemId, uint worldId, MarketPricing pricingResponse)
        {
            if (pricingResponse.HistoryUnavailable && _marketBoardCache.TryGetValue((itemId, worldId), out var previous))
            {
                pricingResponse.KeepHistoryFrom(previous);
            }

            _marketBoardCache[(itemId, worldId)] = pricingResponse;
            _requestedItems.TryRemove((itemId, worldId), out _);
            _holdUntil.TryRemove((itemId, worldId), out _);
            SaveCache();
            _mediator?.Publish(new MarketCacheUpdatedMessage(itemId, worldId));
        }
    }
}
