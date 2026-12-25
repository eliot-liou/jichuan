using System.Windows.Media;

namespace Jichuan.App.Theme;

public enum ThemeId
{
    ProfessionalTech = 0,
    MinimalWhite = 1,
    Magazine = 2,
    MorningPaper = 3,
    NightEdition = 4,
    Doodle = 5
}

/// <summary>一套界面风格的全部设计变量。</summary>
public sealed class ThemeDefinition
{
    public required ThemeId Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Description { get; init; }
    public required Color Bg { get; init; }
    public required Color Surface { get; init; }
    public required Color Sidebar { get; init; }
    public required Color Text { get; init; }
    public required Color Muted { get; init; }
    public required Color Line { get; init; }
    public required Color Primary { get; init; }
    public required Color PrimaryInk { get; init; }
    public required Color OnPrimary { get; init; }
    public required Color Accent { get; init; }
    public required Color Ok { get; init; }
    public required Color Warn { get; init; }
    public required Color Danger { get; init; }
    public double Radius { get; init; } = 8;
    public double BorderThickness { get; init; } = 1;
    public bool Dashed { get; init; }
    /// <summary>点状硬阴影（手绘风）；null 表示使用柔和阴影。</summary>
    public Color? HardShadow { get; init; }
    public double HardShadowDepth { get; init; } = 4;
    public bool Dark { get; init; }
    public bool SerifTitles { get; init; }
    public required string UiFont { get; init; }
    public required string DisplayFont { get; init; }

    /// <summary>幽灵按钮悬停边框色（对应 Electron --line 悬停加深）。</summary>
    public Color? LineHover { get; init; }
    /// <summary>分段条「进行中」段颜色（对应 Electron .segbar i.part）。</summary>
    public Color? Part { get; init; }
    /// <summary>排队状态点颜色（对应 Electron --slate）。</summary>
    public Color? Slate { get; init; }

    /// <summary>四色预览（设置页主题卡）。</summary>
    public Color[] Swatches => new[] { Bg, Surface, Primary, Accent };
}

public static class ThemeCatalog
{
    public static readonly IReadOnlyList<ThemeDefinition> All = new List<ThemeDefinition>
    {
        new()
        {
            Id = ThemeId.ProfessionalTech,
            DisplayName = "专业科技",
            Description = "冷灰蓝 · 信息密集 · 表格与分段进度",
            Bg = Hex("#F5F7FB"), Surface = Hex("#FFFFFF"), Sidebar = Hex("#EDF1F8"),
            Text = Hex("#0F172A"), Muted = Hex("#47536B"), Line = Hex("#E2E8F0"),
            Primary = Hex("#2457F5"), PrimaryInk = Hex("#1D49D8"), OnPrimary = Hex("#FFFFFF"),
            Accent = Hex("#0F8F8E"), Ok = Hex("#16A34A"), Warn = Hex("#D97706"), Danger = Hex("#DC2626"),
            Radius = 8, BorderThickness = 1, Dashed = false,
            LineHover = Hex("#C6D0E0"), Part = Hex("#A8BEFB"), Slate = Hex("#64748B"),
            UiFont = "Segoe UI Variable Display, Segoe UI Variable, Segoe UI, Microsoft YaHei UI",
            DisplayFont = "Segoe UI Variable Display, Segoe UI Variable, Segoe UI, Microsoft YaHei UI"
        },
        new()
        {
            Id = ThemeId.MinimalWhite,
            DisplayName = "极简白",
            Description = "大留白 · 细线 · 超大速度数字",
            Bg = Hex("#FAFAF9"), Surface = Hex("#FFFFFF"), Sidebar = Hex("#FAFAF9"),
            Text = Hex("#18181B"), Muted = Hex("#6B6B73"), Line = Hex("#E4E4E7"),
            Primary = Hex("#18181B"), PrimaryInk = Hex("#333333"), OnPrimary = Hex("#FFFFFF"),
            Accent = Hex("#2563EB"), Ok = Hex("#15803D"), Warn = Hex("#B45309"), Danger = Hex("#B91C1C"),
            Radius = 10, BorderThickness = 1, Dashed = false,
            UiFont = "Microsoft YaHei UI", DisplayFont = "Microsoft YaHei UI"
        },
        new()
        {
            Id = ThemeId.Magazine,
            DisplayName = "杂志编辑",
            Description = "纸底黑线 · 衬线标题 · 红色点题",
            Bg = Hex("#F4F1EA"), Surface = Hex("#FFFFFF"), Sidebar = Hex("#F4F1EA"),
            Text = Hex("#111111"), Muted = Hex("#555555"), Line = Hex("#111111"),
            Primary = Hex("#C8231B"), PrimaryInk = Hex("#A81B15"), OnPrimary = Hex("#FFFFFF"),
            Accent = Hex("#111111"), Ok = Hex("#146C2E"), Warn = Hex("#8A5A00"), Danger = Hex("#B00020"),
            Radius = 2, BorderThickness = 1, Dashed = false,
            UiFont = "Microsoft YaHei UI", DisplayFont = "SimSun", SerifTitles = true
        },
        new()
        {
            Id = ThemeId.MorningPaper,
            DisplayName = "晨报版",
            Description = "无侧栏 · 整版报纸头版布局",
            Bg = Hex("#F4F1EA"), Surface = Hex("#FFFFFF"), Sidebar = Hex("#F4F1EA"),
            Text = Hex("#111111"), Muted = Hex("#555555"), Line = Hex("#111111"),
            Primary = Hex("#C8231B"), PrimaryInk = Hex("#A81B15"), OnPrimary = Hex("#FFFFFF"),
            Accent = Hex("#111111"), Ok = Hex("#146C2E"), Warn = Hex("#8A5A00"), Danger = Hex("#B00020"),
            Radius = 0, BorderThickness = 2, Dashed = false,
            UiFont = "Microsoft YaHei UI", DisplayFont = "SimSun", SerifTitles = true
        },
        new()
        {
            Id = ThemeId.NightEdition,
            DisplayName = "夜刊版",
            Description = "暗色跨页 · 竖排书脊 · 大字速度",
            Bg = Hex("#171410"), Surface = Hex("#1E1A14"), Sidebar = Hex("#171410"),
            Text = Hex("#F2EDE3"), Muted = Hex("#A39B8C"), Line = Hex("#4A4238"),
            Primary = Hex("#E5484D"), PrimaryInk = Hex("#EF6A5F"), OnPrimary = Hex("#FFFFFF"),
            Accent = Hex("#F2EDE3"), Ok = Hex("#7BC67B"), Warn = Hex("#E0A94F"), Danger = Hex("#F0716B"),
            Radius = 0, BorderThickness = 1, Dashed = false, Dark = true,
            UiFont = "Microsoft YaHei UI", DisplayFont = "SimSun", SerifTitles = true
        },
        new()
        {
            Id = ThemeId.Doodle,
            DisplayName = "手绘涂鸦",
            Description = "便签 · 胶带 · 虚线 · 彩色硬阴影",
            Bg = Hex("#FFFEF5"), Surface = Hex("#FFFEF5"), Sidebar = Hex("#FFFEF5"),
            Text = Hex("#2C2C2C"), Muted = Hex("#66604F"), Line = Hex("#2C2C2C"),
            Primary = Hex("#2C2C2C"), PrimaryInk = Hex("#111111"), OnPrimary = Hex("#FFFEF5"),
            Accent = Hex("#FF6B6B"), Ok = Hex("#146C2E"), Warn = Hex("#8A5A00"), Danger = Hex("#C0392B"),
            Radius = 2, BorderThickness = 2, Dashed = true,
            HardShadow = Hex("#FFD93D"), HardShadowDepth = 4,
            // 与 Electron home-d 一致：--font-body = Nunito/Segoe UI；--font-sans = Baloo 2/Comic Sans MS/Trebuchet
            UiFont = "Nunito, Segoe UI, Microsoft YaHei UI",
            DisplayFont = "Baloo 2, Comic Sans MS, Trebuchet MS, Microsoft YaHei UI"
        }
    };

    public static ThemeDefinition Get(ThemeId id) => All.First(t => t.Id == id);

    private static Color Hex(string s) => (Color)ColorConverter.ConvertFromString(s);
}
