# UI plan (2026-11-26)

Owner ask: "Build a simple icon for the app and plan a UI change. No square buttons, everything should look nice." Plan drafted with a Fable design review (read the XAML only; glyph code points are from memory, check them in Character Map). Owner decisions are Decision 13 in `PLAN.md`.

## Icon

A blue rounded tile holding one white rounded frame (the shared window) around an amber dot (the view's colour dot). Reads as "one window, one task".

```svg
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256">
  <defs>
    <linearGradient id="g" x1="0" y1="0" x2="0" y2="1">
      <stop offset="0" stop-color="#4F8BFF"/>
      <stop offset="1" stop-color="#1D4ED8"/>
    </linearGradient>
  </defs>
  <rect x="16" y="16" width="224" height="224" rx="56" fill="url(#g)"/>
  <rect x="62" y="62" width="132" height="132" rx="34" fill="none" stroke="#FFFFFF" stroke-width="22"/>
  <circle cx="128" cy="128" r="26" fill="#FFC53D"/>
</svg>
```

- 16/20/24 px: separate drawing: full-bleed flat `#2563EB` tile (`x=0 w=256 rx=60`), frame `x=52 w=152 rx=36 stroke-width=32`, dot `r=32`.
- Built (UI PR 1): sources are `src/Focus/Assets/Focus.svg` (32 px and up), `Focus-16.svg` (16 and 24) and `Focus-20.svg` (20); `python tools/make_ico.py` writes `Focus.ico`. The drawings above were nudged so straight edges fall on whole pixels: large frame `x=68 w=120 rx=32 stroke-width=24` (crisp at 32, 64, 256; inner edge at 48); small ones are drawn in a 16- and a 20-unit grid.
- Sizes 16, 20, 24, 32, 40, 48, 64, 256 into `src/Focus/Assets/Focus.ico`; `ApplicationIcon` in `Focus.csproj`; window icon; tray (`Tray.cs`, replace `SystemIcons.Application`, load at `SystemInformation.SmallIconSize`). Same coloured tile on light and dark taskbars.

## Design language

- **Radii:** 4 inline icon buttons · 8 buttons, inputs, rows, tabs · 12 menus, toast, drop strip · pills fully round. Nothing square.
- **Spacing:** 4 · 8 · 12 · 16 · 24. Chrome row 44; controls 32; icon buttons 32×32 with 16 px glyph; tab buttons 20×20.
- **Type:** `Segoe UI Variable Text, Segoe UI`: 13 body, 13 semibold pill/active tab, 12 captions/counts, 11 semibold group headers, 20 semibold empty-state title.
- **View colours** only for dots, the active tab's 2 px indicator and the hot drop target.
- **States:** hover = Subtle fill; pressed = deeper + 0.98 scale; keyboard focus = 2 px Accent ring, 2 px offset; disabled 40%.
- **Motion:** 120 ms hover fades; 160 ms ease-out for menus, toast, drop strip (opacity + 8 px slide). None when `SystemParameters.ClientAreaAnimation` is false.
- **Icons:** Segoe Fluent Icons (Close E8BB, Add E710, Globe E774, Mail E715, ChevronDown E70D, ChevronRight E76C, Pop out E8A7, Rename E8AC, Colour E790, Undo E7A7, Refresh E72C, Check E73E). Give back to desktop Forward E72A; app with no icon Multitask E737; E8A7 only marks a popped-out tab and the view's Pop out button.

| Token | Light | Dark |
|---|---|---|
| Surface (chrome) | `#F3F3F3` | `#202020` |
| Content | `#FFFFFF` | `#272727` |
| Subtle (hover) | `#0F000000` | `#14FFFFFF` |
| Stroke | `#1A000000` | `#1FFFFFFF` |
| Fg | `#1B1B1B` | `#FFFFFF` |
| Muted | `#5F6368` | `#A8ADB4` |
| Accent | `#2563EB` | `#6EA0FF` |
| Danger | `#C42B1C` | `#FF99A4` |

Follow the system theme live (`SystemEvents.UserPreferenceChanged`); map to `SystemColors` in high contrast. Brushes become `DynamicResource`.

## Changes by surface (priority order)

1. Default square buttons in `ViewWindow.xaml` (`LayoutButton`, `EmailButton`, `+ Web`, `+ Window`) and the toast action (`Toast.cs`): 32×32 icon buttons; merge the two "+" into one round Add button with a menu (New web tab · Add open window).
2. `RenameBox`, `AddressBar`: radius 8, Subtle fill, Accent bottom line on focus; address bar as a pill with leading globe/lock and trailing refresh.
3. Tabs (`TabBar.xaml`): rounded radius-8 tabs with 4 px gaps; active = Content fill + hairline + 2 px view-colour underline; Subtle hover.
4. Tab buttons (Decision 13, changes Decision 2): ✕ closes (Danger on hover); a give-back icon returns the window to the desktop; both 20×20, on hover/active, with tooltips.
5. Pill: 28 high, fully round, hairline, token hover (drop `#C4C8CE`). Added 2026-11-28 (owner): the wheel over the view pill in the Focus window steps views like the overlay's views half (`ViewWheel`, shared with it: whole notches, one switch at most every 90 ms, parked views passed by; a popped-out view it lands on comes to the front in its own window, owner 2026-12-04). Not in a popped-out view's window, where switching the main window's view would be confusing.
6. All menus (view menu, right-click, window picker; built in `ViewWindow.xaml.cs`): one shared style: radius 12, shadow, 8 px padding, 32 px rows radius 6, no icon gutter; real app icons in the window picker.
7. Sidebar: chevron group headers (11 semibold, Muted count) instead of the default Expander; 1 px splitter with a 6 px hit area.
8. Email panel: header with count and close; empty state with mail glyph and two lines.
9. Toast: inset rounded card (radius 12, 8 px margin), accent text Undo.
10. Empty state: 64 px icon mark, title, one line, two buttons (New web tab, Add window).
11. Drop strip (`DropStrip.cs`): tokens instead of hard-coded colours; hot target in the view's own colour, fading in.
12. Tray menu (`Tray.cs`): WPF menu with the shared style (dark mode, rounded) instead of WinForms `ContextMenuStrip`.
13. Focus's own title bar: dark title bar with the theme (`DWMWA_USE_IMMERSIVE_DARK_MODE`); last and optional: merge into the chrome row (`WindowChrome`) with Mica behind the chrome only (`Host` stays opaque).
14. View overlay pill (`ViewOverlay.xaml`, Decision 16): 38 high, fully round, hairline, menu shadow, Subtle hover; a click opens the view list under (or over) it. Changed: owner 2026-11-28: split into two halves with a 1 px Stroke divider. Views half (dot, name in a fixed 120 slot, chevron): click for the view list; the mouse wheel over it steps through views (down = next, list order, wrapping; parked views passed by). Apps half (shown tab's icon + title in a fixed 150 slot, ellipsised, chevron; the fixed slots keep the halves still under the pointer): click for a list of the view's tabs (same look and placement); the wheel steps through its tabs in tab-bar order (top, left, bottom; popped-out ones come to the front; emails and greyed tabs passed by; nothing while the view is parked). "No apps" when the view has none. The wheel is the pill's own WM_MOUSEWHEEL (no hooks), whole notches only, one switch at most every 90 ms. Drag from either half. Added 2026-11-29 (owner): a search section after the apps half, past the same divider, in a fixed 92 slot: a 26-high round Stroke outline holding the Search glyph (E721) and a muted "Search" (13), Subtle hover like the halves, tooltip and automation name "Search views and tabs". A click opens the quick switcher's search lined up with the pill (card edges on the pill's card's, 4 px gap, below or above as the lists open, sliding from the pill; opening upwards, the box is at the switcher's bottom next to the pill with the results above it, rows in the same order); a click there again closes it. The wheel over it does nothing; dragging from it moves the pill.

## Also

Keyboard focus visuals (tab buttons are not focusable today) · `AutomationProperties.Name` on glyph buttons · high contrast · tooltips with shortcuts on every icon button · tab-strip overflow fade · DPI check at 125/150 % with `UseLayoutRounding` · first-run hint pointing at the drop strip.

## PRs, in order

| # | PR | Model |
|---|---|---|
| 1 | Icon: SVG + multi-size .ico, `ApplicationIcon`, window and tray icon | sonnet |
| 2 | Theme tokens: `Theme/Light.xaml` + `Dark.xaml`, `DynamicResource` sweep, live theme switch, dark title bar | sonnet |
| 3 | Control styles (button, icon button, text box, focus ring) on `ViewWindow.xaml`, `Toast.cs`, `EmailPanel.xaml`; merged Add button | sonnet |
| 4 | Tabs and sidebar, new tab buttons (Decision 13) | sonnet |
| 5 | Menus: shared style, view menu rows, window picker icons, WPF tray menu | sonnet |
| 6 | Drop strip, empty state, motion with reduced-motion guard | sonnet |
| 7 | Accessibility: names, tab order, high contrast, DPI | haiku/sonnet |
| 8 | Custom title bar + Mica (optional, last; touches `Host` offsets and title-bar cropping). Built 2026-11-27 without Mica (PLAN.md Decision 14) | opus |
