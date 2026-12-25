using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Jichuan.App.Theme;

/// <summary>
/// 主题管理器：把当前主题写入 Application.Resources，
/// 所有 XAML 通过 DynamicResource 引用，切换时即时生效。
/// </summary>
public static class ThemeManager
{
    public static ThemeId Current { get; private set; } = ThemeId.ProfessionalTech;

    public static ThemeDefinition Def => ThemeCatalog.Get(Current);

    public static event Action? Changed;

    public static void Apply(ThemeId id)
    {
        Current = id;
        var def = ThemeCatalog.Get(id);
        var res = Application.Current.Resources;

        res["Brush.Bg"] = Solid(def.Bg);
        res["Brush.Surface"] = Solid(def.Surface);
        res["Brush.Sidebar"] = Solid(def.Sidebar);
        res["Brush.Text"] = Solid(def.Text);
        res["Brush.Muted"] = Solid(def.Muted);
        res["Brush.Line"] = Solid(def.Line);
        res["Brush.Primary"] = Solid(def.Primary);
        res["Brush.PrimaryInk"] = Solid(def.PrimaryInk);
        res["Brush.OnPrimary"] = Solid(def.OnPrimary);
        res["Brush.Accent"] = Solid(def.Accent);
        res["Brush.Ok"] = Solid(def.Ok);
        res["Brush.Warn"] = Solid(def.Warn);
        res["Brush.Danger"] = Solid(def.Danger);
        res["Brush.Hover"] = Solid(WithAlpha(def.Text, 0x12));
        res["Brush.Pressed"] = Solid(WithAlpha(def.Text, 0x20));
        res["Brush.SoftPrimary"] = Solid(WithAlpha(def.Primary, 0x1A));
        res["Brush.LineHover"] = Solid(def.LineHover ?? WithAlpha(def.Text, 0x2E));
        res["Brush.Part"] = Solid(def.Part ?? WithAlpha(def.Primary, 0x66));
        res["Brush.Slate"] = Solid(def.Slate ?? def.Muted);

        res["Radius.Card"] = new CornerRadius(def.Radius);
        res["Radius.Button"] = new CornerRadius(Math.Min(def.Radius + 2, 10));
        res["Radius.Value"] = def.Radius;
        res["Border.Thickness"] = def.BorderThickness;
        res["Border.DashArray"] = def.Dashed ? new DoubleCollection { 3, 2 } : new DoubleCollection();

        res["Font.UI"] = new FontFamily(def.UiFont);
        res["Font.Display"] = new FontFamily(def.DisplayFont);

        Effect effect = def.HardShadow is Color hs
            ? new DropShadowEffect
            {
                Color = hs,
                ShadowDepth = def.HardShadowDepth,
                Direction = 315,
                BlurRadius = 0,
                Opacity = 1
            }
            : def.Dark
                ? new DropShadowEffect { Color = Colors.Black, ShadowDepth = 0, BlurRadius = 0, Opacity = 0 }
                : new DropShadowEffect { Color = def.Text, ShadowDepth = 1, Direction = 270, BlurRadius = 4, Opacity = 0.10 };
        res["Effect.Card"] = effect;

        Changed?.Invoke();
    }

    private static SolidColorBrush Solid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
}
