using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Jichuan.App.Converters;

/// <summary>
/// 状态文本 → 可见性：parameter 用「|」分隔的状态白名单，命中则 Visible。
/// 与 Electron 版操作列按状态显隐按钮的逻辑一致。
/// </summary>
public sealed class StatusToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var list = (parameter as string)?.Split('|') ?? Array.Empty<string>();
        return value is string s && list.Contains(s) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
