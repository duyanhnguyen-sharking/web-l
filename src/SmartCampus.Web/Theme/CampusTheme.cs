using MudBlazor;

namespace SmartCampus.Web.Theme;

public static class CampusTheme
{
    public static readonly MudTheme Theme = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#0369A1",
            PrimaryDarken = "#075985",
            PrimaryLighten = "#0284C7",
            Secondary = "#14171D",
            Tertiary = "#15803D",
            Info = "#1D4ED8",
            Success = "#15803D",
            Warning = "#B45309",
            Error = "#C81E1E",
            Background = "#F6F7F9",
            BackgroundGray = "#ECEFF3",
            Surface = "#FFFFFF",
            AppbarBackground = "#FFFFFF",
            AppbarText = "#14171D",
            DrawerBackground = "#FFFFFF",
            DrawerText = "#14171D",
            DrawerIcon = "#596375",
            TextPrimary = "#14171D",
            TextSecondary = "#525B6B",
            ActionDefault = "#525B6B",
            LinesDefault = "rgba(20, 23, 29, 0.09)",
            LinesInputs = "rgba(20, 23, 29, 0.18)",
            TableLines = "rgba(20, 23, 29, 0.08)",
            TableHover = "#F2F4F7",
            TableStriped = "#F9FAFB"
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#2EA8E6",
            PrimaryDarken = "#0284C7",
            PrimaryLighten = "#67C3F0",
            Secondary = "#21262F",
            Tertiary = "#34B37E",
            Info = "#4C8BF5",
            Success = "#34B37E",
            Warning = "#D99429",
            Error = "#E05252",
            Background = "#13161B",
            BackgroundGray = "#0E1014",
            Surface = "#181C22",
            AppbarBackground = "#0E1014",
            AppbarText = "#EDF0F5",
            DrawerBackground = "#0E1014",
            DrawerText = "#EDF0F5",
            DrawerIcon = "#8B95A7",
            TextPrimary = "#EDF0F5",
            TextSecondary = "#9AA3B2",
            ActionDefault = "#9AA3B2",
            LinesDefault = "rgba(237, 240, 245, 0.08)",
            LinesInputs = "rgba(237, 240, 245, 0.16)",
            TableLines = "rgba(237, 240, 245, 0.08)",
            TableHover = "#1E232B",
            TableStriped = "#151920"
        },
        Typography = new Typography
        {
            Default = new Default
            {
                FontFamily = ["Segoe UI Variable", "Segoe UI", "system-ui", "-apple-system", "BlinkMacSystemFont", "sans-serif"],
                FontSize = "0.875rem",
                FontWeight = 400,
                LineHeight = 1.45,
                LetterSpacing = "0"
            },
            H5 = new H5
            {
                FontFamily = ["Segoe UI Variable", "Segoe UI", "system-ui", "sans-serif"],
                FontSize = "1.5rem",
                FontWeight = 500,
                LineHeight = 1.2,
                LetterSpacing = "-0.015em"
            },
            H6 = new H6
            {
                FontFamily = ["Segoe UI Variable", "Segoe UI", "system-ui", "sans-serif"],
                FontSize = "1rem",
                FontWeight = 500,
                LineHeight = 1.3,
                LetterSpacing = "0"
            },
            Subtitle1 = new Subtitle1
            {
                FontFamily = ["Segoe UI Variable", "Segoe UI", "system-ui", "sans-serif"],
                FontSize = "0.9375rem",
                FontWeight = 500,
                LineHeight = 1.35,
                LetterSpacing = "0"
            },
            Subtitle2 = new Subtitle2
            {
                FontFamily = ["Segoe UI Variable", "Segoe UI", "system-ui", "sans-serif"],
                FontSize = "0.875rem",
                FontWeight = 500,
                LineHeight = 1.35,
                LetterSpacing = "0"
            },
            Body1 = new Body1
            {
                FontFamily = ["Segoe UI Variable", "Segoe UI", "system-ui", "sans-serif"],
                FontSize = "0.875rem",
                FontWeight = 400,
                LineHeight = 1.5,
                LetterSpacing = "0"
            },
            Body2 = new Body2
            {
                FontFamily = ["Segoe UI Variable", "Segoe UI", "system-ui", "sans-serif"],
                FontSize = "0.8125rem",
                FontWeight = 400,
                LineHeight = 1.45,
                LetterSpacing = "0"
            },
            Button = new Button
            {
                FontFamily = ["Segoe UI Variable", "Segoe UI", "system-ui", "sans-serif"],
                FontSize = "0.8125rem",
                FontWeight = 500,
                LetterSpacing = "0",
                TextTransform = "none"
            },
            Caption = new Caption
            {
                FontFamily = ["Segoe UI Variable", "Segoe UI", "system-ui", "sans-serif"],
                FontSize = "0.75rem",
                FontWeight = 400,
                LineHeight = 1.4,
                LetterSpacing = "0"
            }
        },
        LayoutProperties = new LayoutProperties
        {
            DefaultBorderRadius = "8px",
            DrawerWidthLeft = "256px",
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
        var handlers = OnChanged;
        if (handlers is null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            try
            {
                ((Action)d).Invoke();
            }
            catch
            {
                // Isolate disposed subscribers so active components still update theme
            }
        }
    }
}
