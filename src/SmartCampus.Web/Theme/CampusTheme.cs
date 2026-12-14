using MudBlazor;

namespace SmartCampus.Web.Theme;

public static class CampusTheme
{
    public static readonly MudTheme Theme = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#0284C7",
            Secondary = "#0F172A",
            Tertiary = "#10B981",
            Info = "#38BDF8",
            Success = "#10B981",
            Warning = "#F59E0B",
            Error = "#EF4444",
            Background = "#F1F5F9",
            Surface = "#FFFFFF",
            AppbarBackground = "#0F172A",
            AppbarText = "#F1F5F9",
            DrawerBackground = "#FFFFFF",
            DrawerText = "#1E293B",
            DrawerIcon = "#475569",
            LinesDefault = "#E2E8F0",
            TableLines = "#E2E8F0"
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#38BDF8",
            PrimaryDarken = "#0284C7",
            PrimaryLighten = "#8ED5FF",
            Secondary = "#3198DC",
            Tertiary = "#818CF8",
            Info = "#3B82F6",
            Success = "#10B981",
            Warning = "#F59E0B",
            Error = "#EF4444",
            Background = "#0B1120",
            BackgroundGray = "#0D1322",
            Surface = "#111827",
            AppbarBackground = "#0F172A",
            AppbarText = "#F1F5F9",
            DrawerBackground = "#0F172A",
            DrawerText = "#F1F5F9",
            DrawerIcon = "#94A3B8",
            TextPrimary = "#F1F5F9",
            TextSecondary = "#94A3B8",
            ActionDefault = "#94A3B8",
            LinesDefault = "#1E293B",
            LinesInputs = "#334155",
            TableLines = "#1E293B",
            TableHover = "#151B2B",
            TableStriped = "#0F172A"
        },
        Typography = new Typography
        {
            Default = new Default
            {
                FontFamily = ["Inter", "Segoe UI", "-apple-system", "BlinkMacSystemFont", "sans-serif"],
                FontSize = "0.875rem",
                LineHeight = 1.45
            },
            H5 = new H5
            {
                FontFamily = ["Inter", "Segoe UI", "sans-serif"],
                FontSize = "1.5rem",
                FontWeight = 700,
                LetterSpacing = "-0.01em"
            },
            H6 = new H6
            {
                FontFamily = ["Inter", "Segoe UI", "sans-serif"],
                FontSize = "1rem",
                FontWeight = 600
            },
            Subtitle1 = new Subtitle1
            {
                FontFamily = ["Inter", "Segoe UI", "sans-serif"],
                FontSize = "1rem",
                FontWeight = 600
            },
            Caption = new Caption
            {
                FontFamily = ["Inter", "Segoe UI", "sans-serif"],
                FontSize = "0.78rem"
            }
        },
        LayoutProperties = new LayoutProperties
        {
            DefaultBorderRadius = "10px",
            DrawerWidthLeft = "260px",
            AppbarHeight = "56px"
        }
    };
}

public sealed class UiThemeState
{
    public bool IsDarkMode { get; private set; } = true;
    public event Action? OnChanged;

    public void Toggle()
    {
        IsDarkMode = !IsDarkMode;
        OnChanged?.Invoke();
    }
}
