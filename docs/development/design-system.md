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

## Action hierarchy

| Role | Style | Fill / text tokens | States |
|---|---|---|---|
| Secondary | `CadenceSecondaryButtonStyle` (pure alias of `CadenceButtonStyle`, unchanged Settings 2.0 button) | `SurfaceBrush` / `TextPrimaryBrush` | hover SurfaceHover + Accent border, pressed AccentSoft, focus Accent border |
| Primary | `CadencePrimaryButtonStyle` | `PrimaryActionBrush` / `OnPrimaryActionBrush` | hover `PrimaryActionHoverBrush`, pressed `PrimaryActionPressedBrush`, keyboard focus `FocusRingBrush` ring |
| Destructive | `CadenceDestructiveButtonStyle` | `DestructiveActionBrush` / `OnDestructiveActionBrush` | hover `DestructiveActionHoverBrush`, pressed `DestructiveActionPressedBrush`, keyboard focus ring |

**Semantic tokens.** `ThemeManager` writes the action tokens for every theme:

- Primary = Accent, hover = ControlActive, pressed = ControlThumb.
- Destructive = Danger, with hover and pressed blended 18% and 34% toward TextPrimary.
- On-action text = the Window colour.
- Focus ring = TextPrimary.

Light text fails on several accents (1.18–2.60:1), so text on filled actions is the dark Window colour. The tests
enforce these minimums in all six themes:

- 4.5:1 for enabled text in the normal, hover and pressed states.
- 3:1 for fills and the focus ring against window, surface and raised surface.

Measured enabled text ranges are 7.25–21.00:1 (primary) and 5.76–9.89:1 (destructive). Disabled states are reported
but exempt (WCAG 1.4.3).

**Metrics.** Primary and destructive are `BasedOn` `CadenceButtonStyle` (font, padding, minimum height, radius). The
tests require identical layout to secondary, for plain and access-key labels, across 3 profiles × 3 text sizes.

**Focus ring.** The ring is drawn 3 px outside the control (`CadenceFocusRing*` tokens), so it never changes layout.
`FocusVisualStyle` is null on these two styles, because the ring replaces the dotted rectangle.

**Label colour.** The application's implicit `TextBlock` style (`Controls.xaml`) sets `TextPrimaryBrush`. For string
content, the `TextBlock` that `ContentPresenter` generates lives inside the presenter's own template. Implicit-style
lookup for it goes straight to the Application, so a button `Foreground`, `Style.Resources` or template resources
cannot change its colour.

`ActionLabelTemplateSelector` therefore supplies the label using the same rule as WPF: a `TextBlock` for plain
strings, and `AccessText` when the string contains `_`. The colour is set locally, while the typography still comes
from the implicit style. Non-string content keeps the default behaviour. A rendered test checks the label's effective
`Foreground` and counts exact text-colour pixels in every theme.

**Not yet verifiable offscreen:** hover, pressed and keyboard-focus rendering. Template triggers are verified
statically; their colours are verified by contrast. A live desktop check needs separate approval.

## Dead-definition cleanup

V1.1 removes 77 shadowed definitions in eight focused families without changing any effective global value.
The 244-key effective-style snapshots and all 2,460 existing gallery images remain identical across the cleanup.
Three earlier definitions still supply live `BasedOn` chains and are deliberately retained, as are all Settings
compatibility aliases. See [dead-style cleanup](design-system-cleanup.md) for the retained bases, lint counts,
commit sequence and evidence boundaries.

The primary/destructive styles above are new definitions, not workspace adoption. Their dedicated action sheets
and rendered-label checks are separate from the unchanged existing-control gallery. A changelog update can move
later text outside the gallery's fixed 1100×800 UpdatesView crop; that is a reviewed content difference, not a
claim that the cropped footer remains visible or that every screenshot is identical.

## Not yet in the design system

- Adoption by other workspaces is V1.2 and starts only after the foundation is qualified.
- The AV2 visualizer, its colours and its geometry are not part of the design system.
