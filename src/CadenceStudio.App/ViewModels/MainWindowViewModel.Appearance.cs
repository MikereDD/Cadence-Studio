using CadenceStudio.App.Mvvm;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Enums;

namespace CadenceStudio.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private AppTheme _currentTheme;
    private TypographyProfile _currentTypography;
    private TextScale _currentTextSize;
    private bool _reduceMotion;
    private bool _isNowPlayingExpanded;
    private bool _closeToTray;
    private bool _minimizeToTray;

    public RelayCommand<string> ApplyThemeCommand { get; private set; } = null!;
    public RelayCommand<string> ApplyTypographyCommand { get; private set; } = null!;
    public RelayCommand<string> ApplyTextSizeCommand { get; private set; } = null!;
    public RelayCommand ToggleReducedMotionCommand { get; private set; } = null!;
    public RelayCommand ToggleNowPlayingModeCommand { get; private set; } = null!;
    public RelayCommand ToggleCloseToTrayCommand { get; private set; } = null!;
    public RelayCommand ToggleMinimizeToTrayCommand { get; private set; } = null!;

    public AppTheme CurrentTheme
    {
        get => _currentTheme;
        private set
        {
            if (SetProperty(ref _currentTheme, value))
            {
                NotifyThemeSelection();
            }
        }
    }

    public string ThemeName => CurrentTheme switch
    {
        AppTheme.OledBlack => "OLED Black",
        AppTheme.Graphite => "Graphite",
        AppTheme.MidnightIndigo => "Midnight Indigo",
        AppTheme.ObsidianGold => "Obsidian Gold",
        AppTheme.AuroraPulse => "Aurora Pulse",
        _ => "Dark Monochrome"
    };

    public string ThemeDescription => CurrentTheme switch
    {
        AppTheme.OledBlack => "True-black surfaces for OLED displays with restrained cool accents.",
        AppTheme.Graphite => "Balanced charcoal surfaces with neutral silver controls and clear separation.",
        AppTheme.MidnightIndigo => "Midnight blue surfaces with clear violet controls and consistent selection states.",
        AppTheme.ObsidianGold => "Obsidian-black surfaces, readable warm-gold controls, and restrained selection highlights.",
        AppTheme.AuroraPulse => "Deep navy surfaces with bright teal controls and clean selection states.",
        _ => "Dark charcoal surfaces with crisp silver accents and clean, readable controls."
    };

    public bool IsDarkMonochromeTheme
    {
        get => CurrentTheme == AppTheme.DarkMonochrome;
        set
        {
            if (!value || CurrentTheme == AppTheme.DarkMonochrome)
                return;

            if (ApplyThemeCommand.CanExecute("DarkMonochrome"))
                ApplyThemeCommand.Execute("DarkMonochrome");
        }
    }
    public bool IsOledBlackTheme
    {
        get => CurrentTheme == AppTheme.OledBlack;
        set
        {
            if (!value || CurrentTheme == AppTheme.OledBlack)
                return;

            if (ApplyThemeCommand.CanExecute("OledBlack"))
                ApplyThemeCommand.Execute("OledBlack");
        }
    }
    public bool IsGraphiteTheme
    {
        get => CurrentTheme == AppTheme.Graphite;
        set
        {
            if (!value || CurrentTheme == AppTheme.Graphite)
                return;

            if (ApplyThemeCommand.CanExecute("Graphite"))
                ApplyThemeCommand.Execute("Graphite");
        }
    }
    public bool IsMidnightIndigoTheme
    {
        get => CurrentTheme == AppTheme.MidnightIndigo;
        set
        {
            if (!value || CurrentTheme == AppTheme.MidnightIndigo)
                return;

            if (ApplyThemeCommand.CanExecute("MidnightIndigo"))
                ApplyThemeCommand.Execute("MidnightIndigo");
        }
    }
    public bool IsObsidianGoldTheme
    {
        get => CurrentTheme == AppTheme.ObsidianGold;
        set
        {
            if (!value || CurrentTheme == AppTheme.ObsidianGold)
                return;

            if (ApplyThemeCommand.CanExecute("ObsidianGold"))
                ApplyThemeCommand.Execute("ObsidianGold");
        }
    }
    public bool IsAuroraPulseTheme
    {
        get => CurrentTheme == AppTheme.AuroraPulse;
        set
        {
            if (!value || CurrentTheme == AppTheme.AuroraPulse)
                return;

            if (ApplyThemeCommand.CanExecute("AuroraPulse"))
                ApplyThemeCommand.Execute("AuroraPulse");
        }
    }

    public TypographyProfile CurrentTypography
    {
        get => _currentTypography;
        private set
        {
            if (SetProperty(ref _currentTypography, value))
            {
                NotifyTypographySelection();
            }
        }
    }

    public string TypographyName => CurrentTypography switch
    {
        TypographyProfile.Precision => "Precision",
        TypographyProfile.Clear => "Clear",
        _ => "Cadence"
    };

    public string TypographyFamilyName => CurrentTypography switch
    {
        TypographyProfile.Precision => "Bahnschrift",
        TypographyProfile.Clear => "Verdana",
        _ => "Segoe UI Variable"
    };

    public string TypographyDescription => CurrentTypography switch
    {
        TypographyProfile.Precision => "A strong geometric presentation with a technical edge and substantial letterforms.",
        TypographyProfile.Clear => "Wide, distinct shapes and generous spacing for maximum readability.",
        _ => "The official Cadence Studio identity: modern Windows typography with excellent clarity."
    };

    public bool IsCadenceTypography
    {
        get => CurrentTypography == TypographyProfile.Cadence;
        set
        {
            if (!value || CurrentTypography == TypographyProfile.Cadence)
                return;

            if (ApplyTypographyCommand.CanExecute("Cadence"))
                ApplyTypographyCommand.Execute("Cadence");
        }
    }
    public bool IsPrecisionTypography
    {
        get => CurrentTypography == TypographyProfile.Precision;
        set
        {
            if (!value || CurrentTypography == TypographyProfile.Precision)
                return;

            if (ApplyTypographyCommand.CanExecute("Precision"))
                ApplyTypographyCommand.Execute("Precision");
        }
    }
    public bool IsClearTypography
    {
        get => CurrentTypography == TypographyProfile.Clear;
        set
        {
            if (!value || CurrentTypography == TypographyProfile.Clear)
                return;

            if (ApplyTypographyCommand.CanExecute("Clear"))
                ApplyTypographyCommand.Execute("Clear");
        }
    }

    public TextScale CurrentTextSize
    {
        get => _currentTextSize;
        private set
        {
            if (SetProperty(ref _currentTextSize, value))
            {
                NotifyTextSizeSelection();
            }
        }
    }

    public string TextSizeName => CurrentTextSize switch
    {
        TextScale.Large => "Large",
        TextScale.ExtraLarge => "Extra Large",
        _ => "Standard"
    };

    public string TextSizeDescription => CurrentTextSize switch
    {
        TextScale.Large => "More comfortable interface text with modestly larger headings, controls, and lyrics.",
        TextScale.ExtraLarge => "Maximum built-in readability for reading-glasses and distance viewing.",
        _ => "Balanced sizing for normal desktop viewing while retaining substantial font weights."
    };

    public bool IsStandardTextSize
    {
        get => CurrentTextSize == TextScale.Standard;
        set
        {
            if (!value || CurrentTextSize == TextScale.Standard)
                return;

            if (ApplyTextSizeCommand.CanExecute("Standard"))
                ApplyTextSizeCommand.Execute("Standard");
        }
    }
    public bool IsLargeTextSize
    {
        get => CurrentTextSize == TextScale.Large;
        set
        {
            if (!value || CurrentTextSize == TextScale.Large)
                return;

            if (ApplyTextSizeCommand.CanExecute("Large"))
                ApplyTextSizeCommand.Execute("Large");
        }
    }
    public bool IsExtraLargeTextSize
    {
        get => CurrentTextSize == TextScale.ExtraLarge;
        set
        {
            if (!value || CurrentTextSize == TextScale.ExtraLarge)
                return;

            if (ApplyTextSizeCommand.CanExecute("ExtraLarge"))
                ApplyTextSizeCommand.Execute("ExtraLarge");
        }
    }

    public bool ReduceMotion
    {
        get => _reduceMotion;
        private set
        {
            if (SetProperty(ref _reduceMotion, value))
            {
                OnPropertyChanged(nameof(MotionPreferenceLabel));
                OnPropertyChanged(nameof(MotionPreferenceDescription));
            }
        }
    }

    public bool IsNowPlayingExpanded
    {
        get => _isNowPlayingExpanded;
        private set
        {
            if (SetProperty(ref _isNowPlayingExpanded, value))
            {
                OnPropertyChanged(nameof(NowPlayingModeLabel));
                OnPropertyChanged(nameof(NowPlayingModeDescription));
            }
        }
    }

    public string NowPlayingModeLabel => IsNowPlayingExpanded ? "Compact" : "Expand";

    public string NowPlayingModeDescription => IsNowPlayingExpanded
        ? "Expanded artwork-led Now Playing focus is active."
        : "Compact Now Playing keeps Library and Queue visible.";

    public string MotionPreferenceLabel => ReduceMotion ? "Reduced motion" : "Subtle motion";

    public string MotionPreferenceDescription => ReduceMotion
        ? "Nonessential hover scaling is disabled while responsive feedback remains."
        : "Crisp hover and press feedback is enabled for the Eye Candy interface.";

    public bool CloseToTray
    {
        get => _closeToTray;
        private set
        {
            if (SetProperty(ref _closeToTray, value))
            {
                OnPropertyChanged(nameof(CloseToTrayLabel));
                OnPropertyChanged(nameof(CloseToTrayDescription));
            }
        }
    }

    public bool MinimizeToTray
    {
        get => _minimizeToTray;
        private set
        {
            if (SetProperty(ref _minimizeToTray, value))
            {
                OnPropertyChanged(nameof(MinimizeToTrayLabel));
                OnPropertyChanged(nameof(MinimizeToTrayDescription));
            }
        }
    }

    public string CloseToTrayLabel => CloseToTray ? "Close to tray on" : "Close to tray off";
    public string CloseToTrayDescription => CloseToTray
        ? "Closing the main window keeps playback alive in the notification area."
        : "Closing the main window exits Cadence Studio completely.";

    public string MinimizeToTrayLabel => MinimizeToTray ? "Minimize to tray on" : "Minimize to tray off";
    public string MinimizeToTrayDescription => MinimizeToTray
        ? "Minimizing hides Cadence Studio from the taskbar while playback continues."
        : "Minimizing keeps Cadence Studio visible on the Windows taskbar.";

    private void InitializeAppearanceState(
        AppTheme theme,
        TypographyProfile typography,
        TextScale textSize,
        bool reduceMotion,
        bool isNowPlayingExpanded,
        bool closeToTray,
        bool minimizeToTray)
    {
        _currentTheme = Enum.IsDefined(theme) ? theme : AppTheme.DarkMonochrome;
        _currentTypography = Enum.IsDefined(typography) ? typography : TypographyProfile.Cadence;
        _currentTextSize = Enum.IsDefined(textSize) ? textSize : TextScale.Standard;
        _reduceMotion = reduceMotion;
        _isNowPlayingExpanded = isNowPlayingExpanded;
        _closeToTray = closeToTray;
        _minimizeToTray = minimizeToTray;
    }

    private void InitializeAppearanceCommands()
    {
        ApplyThemeCommand = new RelayCommand<string>(themeName =>
        {
            if (!Enum.TryParse<AppTheme>(themeName, ignoreCase: true, out var theme))
            {
                return;
            }

            ThemeManager.Apply(theme);
            var changed = CurrentTheme != theme;
            CurrentTheme = theme;
            if (!changed)
            {
                NotifyThemeSelection();
            }

            _settings.Theme = theme;
            RefreshVisualizerBrushes();
            StatusText = $"Theme changed to {ThemeName}.";
        });

        ApplyTypographyCommand = new RelayCommand<string>(profileName =>
        {
            if (!Enum.TryParse<TypographyProfile>(profileName, ignoreCase: true, out var profile))
            {
                return;
            }

            TypographyManager.Apply(profile, CurrentTextSize);
            var changed = CurrentTypography != profile;
            CurrentTypography = profile;
            if (!changed)
            {
                NotifyTypographySelection();
            }

            _settings.Typography = profile;
            StatusText = $"Typography changed to {TypographyName} • {TypographyFamilyName}.";
        });

        ApplyTextSizeCommand = new RelayCommand<string>(scaleName =>
        {
            if (!Enum.TryParse<TextScale>(scaleName, ignoreCase: true, out var scale))
            {
                return;
            }

            TypographyManager.Apply(CurrentTypography, scale);
            var changed = CurrentTextSize != scale;
            CurrentTextSize = scale;
            if (!changed)
            {
                NotifyTextSizeSelection();
            }

            _settings.TextSize = scale;
            StatusText = $"Interface text size changed to {TextSizeName}.";
        });

        ToggleReducedMotionCommand = new RelayCommand(() =>
        {
            ReduceMotion = !ReduceMotion;
            _settings.ReduceMotion = ReduceMotion;
            StatusText = ReduceMotion
                ? "Reduced motion enabled."
                : "Subtle Eye Candy motion enabled.";
        });

        ToggleNowPlayingModeCommand = new RelayCommand(() =>
        {
            IsNowPlayingExpanded = !IsNowPlayingExpanded;
            _settings.IsNowPlayingExpanded = IsNowPlayingExpanded;
            StatusText = IsNowPlayingExpanded
                ? "Expanded Now Playing focus enabled."
                : "Compact Library workspace restored.";
        });


        ToggleCloseToTrayCommand = new RelayCommand(() =>
        {
            CloseToTray = !CloseToTray;
            _settings.CloseToTray = CloseToTray;
            StatusText = CloseToTray
                ? "Closing Cadence Studio will now send it to the system tray."
                : "Closing Cadence Studio will now exit the application.";
        });

        ToggleMinimizeToTrayCommand = new RelayCommand(() =>
        {
            MinimizeToTray = !MinimizeToTray;
            _settings.MinimizeToTray = MinimizeToTray;
            StatusText = MinimizeToTray
                ? "Minimizing Cadence Studio will now send it to the system tray."
                : "Minimizing Cadence Studio will remain on the taskbar.";
        });
    }

    private void NotifyThemeSelection()
    {
        OnPropertyChanged(nameof(ThemeName));
        OnPropertyChanged(nameof(ThemeDescription));
        OnPropertyChanged(nameof(IsDarkMonochromeTheme));
        OnPropertyChanged(nameof(IsOledBlackTheme));
        OnPropertyChanged(nameof(IsGraphiteTheme));
        OnPropertyChanged(nameof(IsMidnightIndigoTheme));
        OnPropertyChanged(nameof(IsObsidianGoldTheme));
        OnPropertyChanged(nameof(IsAuroraPulseTheme));
    }

    private void NotifyTypographySelection()
    {
        OnPropertyChanged(nameof(TypographyName));
        OnPropertyChanged(nameof(TypographyFamilyName));
        OnPropertyChanged(nameof(TypographyDescription));
        OnPropertyChanged(nameof(IsCadenceTypography));
        OnPropertyChanged(nameof(IsPrecisionTypography));
        OnPropertyChanged(nameof(IsClearTypography));
    }

    private void NotifyTextSizeSelection()
    {
        OnPropertyChanged(nameof(TextSizeName));
        OnPropertyChanged(nameof(TextSizeDescription));
        OnPropertyChanged(nameof(IsStandardTextSize));
        OnPropertyChanged(nameof(IsLargeTextSize));
        OnPropertyChanged(nameof(IsExtraLargeTextSize));
    }
}
