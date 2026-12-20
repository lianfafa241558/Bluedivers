using System;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FPSGame.EditorExt
{

/// <summary>数据编辑器的 Tab 类型枚举</summary>
public enum TabType
{
    Mission,
    Camp,
    Airdrop,
    Map,
    Update,
    WeaponModule,
    WeaponUpgrade,
    AboState,
    Weapon,
    Role,
    Booster,
    AdditionalFactor,
}

/// <summary>数据编辑器各 Tab 页的统一契约</summary>
public interface IDataTab
{
    TabType TabType { get; }
    string DisplayName { get; }
    int Count { get; }
    bool HasSelection { get; }
    string SearchFilter { get; set; }
    Vector2 LeftScroll { get; set; }
    Vector2 RightScroll { get; set; }

    /// <summary>是否已完成过一次加载</summary>
    bool IsLoaded { get; }
    /// <summary>是否正在分帧加载</summary>
    bool IsLoading { get; }
    /// <summary>分帧加载进度：已加载数量</summary>
    int LoadedCount { get; }
    /// <summary>分帧加载进度：本次待加载总数</summary>
    int TotalCount { get; }

    /// <summary>重置并开始分帧加载（不阻塞，实际加载由 TickLoad 推进）</summary>
    void Refresh();
    /// <summary>推进分帧加载，耗时不超过 budgetMs 毫秒；返回 true 表示仍在加载</summary>
    bool TickLoad(float budgetMs);

    void DrawLeftPanel(Action drawFooter);
    void DrawRightPanel();
    void MoveSelection(int direction);
    string GetSelectedAssetPath();
    Object GetSelectedData();
}
}
