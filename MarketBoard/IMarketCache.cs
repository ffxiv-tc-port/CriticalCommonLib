using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace CriticalCommonLib.MarketBoard
{
    public interface IMarketCache : IDisposable
    {
        /// <summary>
        /// 目前是否還有任何世界查得到線上市場資料(universalis)。逐個世界執行期判定,
        /// 不按客戶端語言一刀切——universalis 收得到台服(繁中服)8 個世界的資料。
        /// 為 false 時代表問過的世界全部不在 universalis 的世界清單裡,顯示端應該把價格畫成「沒有資料」,
        /// 而不是畫成 0(會誤導)或永遠不會結束的「loading...」。
        /// </summary>
        bool MarketDataAvailable { get; }

        void LoadExistingCache();
        void ClearCache();
        void SaveCache(bool forceSave = false);
        MarketPricing? GetPricing(uint itemId, uint worldId, bool forceCheck);
        MarketCachePricingResult GetPricing(uint itemId, uint worldId, bool ignoreCache, bool forceCheck, out MarketPricing? pricing);
        List<MarketPricing> GetPricing(uint itemId, List<uint> worldIds, bool forceCheck);
        List<MarketPricing> GetPricing(uint itemId, bool forceCheck);

        /// <summary>
        /// 背景定時更新專用：行為同 <c>GetPricing(itemId, worldId, ignoreCache: true, forceCheck: false, out _)</c>，
        /// 只多把請求標成「背景更新」，供查價彙總分來源。
        /// </summary>
        MarketCachePricingResult QueueBackgroundRefresh(uint itemId, uint worldId) =>
            GetPricing(itemId, worldId, true, false, out _);

        ConcurrentDictionary<(uint, uint), MarketPricing> CachedPricing { get; }
        /// <summary>
        /// 不可交易或不能上市場的道具一律不排、回 false（list 多載同此）。
        /// </summary>
        /// <param name="itemId"></param>
        /// <param name="worldId"></param>
        /// <returns>Was the request successful</returns>
        bool RequestCheck(uint itemId, uint worldId, bool forceCheck);
        void RequestCheck(List<uint> itemIds, List<uint> worldIds, bool forceCheck);
        void RequestCheck(List<uint> itemIds, uint worldId, bool forceCheck);
        void RequestCheck(uint itemId, List<uint> worldIDs, bool forceCheck);

        /// <summary>
        /// 背包變動時用：快取裡還沒有這筆才排查價。已有的不論新舊都不排，由背景定時更新依 LastUpdate 年齡處理（那條可先問上傳時間）。
        /// 不可交易、不能上市場、universalis 認不得的世界一律不排、回 false。
        /// </summary>
        bool RequestCheckIfMissing(uint itemId, uint worldId) => RequestCheck(itemId, worldId, false);
    }

    public enum MarketCachePricingResult
    {
        /// <summary>不可交易，或可交易但不能上市場；都不會排查價。</summary>
        Untradable,
        Queued,
        AlreadyQueued,
        Successful,
        NoPricing,
        Disabled
    }
}