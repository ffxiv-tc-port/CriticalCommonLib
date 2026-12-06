using System;
using System.Collections.Generic;

namespace CriticalCommonLib.MarketBoard
{
    /// <summary>查價完成時送出。一律在框架執行緒上叫用。</summary>
    public delegate void ItemPriceRetrievedDelegate(uint itemId, uint worldId, MarketPricing response);

    /// <summary>
    /// 背景更新先問上傳時間、確認沒變時送出（沒有完整抓取）。一律在框架執行緒上叫用。
    /// 只在快取那筆的 LastUpdate 仍等於 <paramref name="expectedLastUpdate"/> 時套用：換成 <paramref name="newLastUpdate"/>、N 日成交數換成 <paramref name="saleCount"/>。
    /// </summary>
    public delegate void ItemPriceConfirmedDelegate(uint itemId, uint worldId, DateTime expectedLastUpdate, DateTime newLastUpdate, int saleCount);

    /// <summary>
    /// 一批查價放棄、這批不會再送 <see cref="ItemPriceRetrievedDelegate"/> 時送出。一律在框架執行緒上叫用。
    /// <paramref name="noData"/>＝重試也不會變好（404、欄位形狀不對、回應缺席、請求本身不對）；否則是暫時性放棄（重試滿、回應過大、例外）。
    /// </summary>
    public delegate void ItemPriceAbandonedDelegate(IReadOnlyList<uint> itemIds, uint worldId, bool noData);

    public interface IUniversalis : IDisposable
    {
        event ItemPriceRetrievedDelegate? ItemPriceRetrieved;
        event ItemPriceConfirmedDelegate? ItemPriceConfirmed;
        event ItemPriceAbandonedDelegate? ItemPriceAbandoned;
        int QueuedCount { get; }
        void SetSaleHistoryLimit(int limit);
        void QueuePriceCheck(uint itemId, uint worldId);

        /// <summary>同 <see cref="QueuePriceCheck(uint, uint)"/>；<paramref name="backgroundRefresh"/> 只影響查價彙總的來源分類。</summary>
        void QueuePriceCheck(uint itemId, uint worldId, bool backgroundRefresh) => QueuePriceCheck(itemId, worldId);

        /// <summary>
        /// 背景定時更新、快取裡已有這筆時用。實作可以先問上傳時間：沒變只送 <see cref="ItemPriceConfirmed"/>，其餘照完整抓取。
        /// </summary>
        void QueueBackgroundRefresh(uint itemId, uint worldId, DateTime cachedLastUpdate) => QueuePriceCheck(itemId, worldId, true);
        public DateTime? LastFailure { get; }
        public bool TooManyRequests { get; }
    }
}
