# Cadence design system (V1.1)

Settings 2.0 is Cadence Studio's visual language. V1.1 promotes its resources under neutral, application-wide
names in `src/CadenceStudio.App/Themes/CadenceDesignSystem.xaml`, which is merged last in `App.xaml`.

## Layers

| Layer | Owner | Lookup |
|---|---|---|
| Colours (`…Color` / `…Brush`) | `ThemeManager`, six themes | `DynamicResource` only |
| Typography (`App…FontSize`, `App…FontFamily`) | `TypographyManager`, three profiles × three text sizes | `DynamicResource` only |
| Metrics (corner radii, padding, heights, opacity) | `CadenceDesignSystem.xaml` | `StaticResource` (never change at runtime) |
| Styles | `CadenceDesignSystem.xaml` | `StaticResource` or `DynamicResource` |

The design system never hard-codes a theme colour or a font size. The visual design gates enforce this: every
brush and font setter on a neutral style must reference a theme- or typography-managed key (`Transparent` is
allowed).

## Metric tokens (values taken from Settings 2.0)

| Key | Value | Used by |
|---|---|---|
| `CadenceCardCornerRadius` | 12 | cards |
| `CadenceControlCornerRadius` | 8 | buttons, switches, navigation |
| `CadenceChoiceCornerRadius` | 9 | choice tiles |
| `CadenceCardPadding` / `CadenceCardMargin` | 18 / 0,0,0,14 | cards |
| `CadenceDividerThickness` / `CadenceDividerMargin` | 1 / 0,14 | dividers |
| `CadenceButtonPadding` | 16,10 | buttons |
| `CadenceChoicePadding` | 14 | choice tiles |
| `CadenceControlMinHeight` | 40 | buttons, switches |
| `CadenceNavigationMinHeight` | 46 | navigation |
| `CadenceChoiceMinHeight` | 72 | choice tiles |
| `CadenceDisabledOpacity` | 0.45 | disabled state |

## Styles and Settings compatibility aliases

| Neutral style | Settings 2.0 alias | Target |
|---|---|---|
| `CadencePageTitleStyle` | `SettingsPageTitleStyle` | TextBlock |
| `CadenceSectionTitleStyle` | `SettingsSectionTitleStyle` | TextBlock |
| `CadenceLabelStyle` | `SettingsLabelStyle` | TextBlock |
| `CadenceDescriptionStyle` | `SettingsDescriptionStyle` | TextBlock |
| `CadenceCardStyle` | `SettingsCardStyle` | Border |
| `CadenceDividerStyle` | `SettingsDividerStyle` | Border |
| `CadenceNavigationStyle` | `SettingsNavigationStyle` | RadioButton |
| `CadenceSwitchStyle` | `SettingsSwitchStyle` | ToggleButton |
| `CadenceChoiceStyle` | `SettingsChoiceStyle` | RadioButton |
| `CadenceButtonStyle` | `SettingsActionButtonStyle` | Button |
| `CadenceVerticalSliderStyle` | `SettingsEqualizerSliderStyle` | Slider |
| `CadenceSliderStyle` | `SettingsHorizontalSliderStyle` | Slider |

`Themes/SettingsControls.xaml` now contains only the aliases. Each alias is `BasedOn` its neutral style and adds
no setters, triggers or resources. SettingsView still merges it locally.

The gates check that:

- every alias is pure
- each neutral style renders pixel-identically to its alias in all six themes and three text sizes
- the full pixel gallery (style cells and the Settings, About, Updates and dialog views) is unchanged against the
  previous commit

`CadenceSwitchStyle` reads `DataContext.ReduceMotion` from its templated parent, as Settings 2.0 did. Outside
Settings that binding has no source and the switch uses the reduced-motion path, which is safe.

## Not yet in the design system

- The primary/destructive action variants and the single on-accent text token (V19) are separate V1.1 stages.
- Adoption by other workspaces is V1.2 and starts only after the foundation is qualified.
- The AV2 visualizer, its colours and its geometry are not part of the design system.
