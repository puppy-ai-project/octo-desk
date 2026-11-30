using CommunityToolkit.Mvvm.ComponentModel;

namespace OctoDesk.Desktop.ViewModels;

/// <summary>
/// 服务器管理左侧分组/筛选导航项（全部、已收藏、已连接及动态用户分组）。
/// </summary>
public sealed partial class ServerManagerNavItem : ObservableObject
{
    public ServerManagerNavItem(string key, string title, string kind, int count, bool isSelected)
    {
        Key = key;
        Title = title;
        Kind = kind;
        Count = count;
        _isSelected = isSelected;
    }

    public string Key { get; }
    public string Title { get; }

    /// <summary>
    /// 导航类型："all" | "favorites" | "connected" | "group"
    /// </summary>
    public string Kind { get; }

    public int Count { get; }

    public bool IsAll => Kind == "all";
    public bool IsFavorites => Kind == "favorites";
    public bool IsConnectedFilter => Kind == "connected";
    public bool IsGroup => Kind == "group";

    [ObservableProperty]
    private bool _isSelected;
}
