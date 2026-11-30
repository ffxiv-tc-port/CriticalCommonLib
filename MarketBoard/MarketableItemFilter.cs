using System;

namespace CriticalCommonLib.MarketBoard;

/// <summary>
/// 這件道具該不該排進 universalis 查價：可交易且有市場分類（ItemSearchCategory ≠ 0）。
/// 規則與 AllaganLib <c>ItemRow.CanBeTraded</c>＋<c>CanBePlacedOnMarket</c> 相同；其餘的 universalis 不會有價格，排了只是白送請求。
/// id 必須是基本 id：帶 HQ 偏移或表裡查不到的一律不排（universalis 只認基本 id）。
/// 純邏輯、不碰 Dalamud；查表委派由呼叫端給，執行緒安全與否跟著委派。
/// </summary>
public sealed class MarketableItemFilter
{
    private readonly Func<uint, (bool IsUntradable, uint SearchCategoryId)?> _lookup;

    /// <param name="lookup">查道具表；查不到回 null。</param>
    public MarketableItemFilter(Func<uint, (bool IsUntradable, uint SearchCategoryId)?> lookup)
    {
        _lookup = lookup;
    }

    public bool IsMarketable(uint itemId)
    {
        return _lookup(itemId) is { IsUntradable: false, SearchCategoryId: not 0 };
    }
}
