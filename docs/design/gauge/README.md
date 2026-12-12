# Gauge

A copy-in design kit extracted from the Dump Debugger app UI. Open [the workbench reference](reference.html) in a browser to try the themes, components, menu, command palette, and motion. It runs offline.

| File | What it is |
| --- | --- |
| [tokens.json](tokens.json) | The source of truth: colour roles for both themes (including the `syn-*`, `diff-*` and `find-*` code colours), font stacks, radii, and motion timings |
| [theme.css](theme.css) | Generated CSS custom properties (`--gauge-*`): dark, light, system, print, and motion with its reduced-motion override |
| [components.css](components.css) | Optional `g-` prefixed components built on the tokens |
| [DESIGN.md](DESIGN.md) | Principles, hierarchy, contrast rules, interaction, and motion |
| [COMPONENTS.md](COMPONENTS.md) | Each component's anatomy, sizes, states, keyboard behaviour, and motion roles |
| [PLATFORMS.md](PLATFORMS.md) | Theme before first paint, native chrome, SVG, exports, print, forced colours, and motion on each stack |
| [reference.html](reference.html) | A working workbench that uses every component |
| `build-theme.py`, `check-contrast.py` | Regenerate `theme.css` and verify contrast after editing tokens |
| [skills/gauge-ui](skills/gauge-ui/SKILL.md) | The `gauge-ui` agent skill. Install or refresh it with `python skills/install.py`, which bundles this checkout's kit and docs |

## Bring Gauge into a project

Copy this directory without its Git metadata, or copy the individual files you need. Your project owns the copy.

For a web project, load `theme.css`, and optionally `components.css`, before your own stylesheet. Then mark the region that uses Gauge:

```html
<link rel="stylesheet" href="theme.css">
<link rel="stylesheet" href="components.css">
<body class="g-root">
  <button class="g-btn g-btn--primary">Retry job</button>
</body>
```

If you only want the palette, skip `components.css` and use the custom properties in your own styles, for example `background: var(--gauge-bg-0)`.

The CSS follows the system theme. Set `data-theme="dark"` or `data-theme="light"` on the document element for an explicit preference, and remove the attribute to follow the system again. To avoid a flash of the wrong theme, apply the stored preference before first paint, as described in [PLATFORMS.md](PLATFORMS.md#apply-the-theme-before-first-paint).

For native apps, map the roles in `tokens.json` to platform colours, fonts, dimensions, and animation timings, and rebuild components from [COMPONENTS.md](COMPONENTS.md). Eight-digit colours use RGBA hex order. A value written `{role}` refers to another role in the same theme; resolve it when you generate constants (see [PLATFORMS.md](PLATFORMS.md#native-window-chrome)). For design or agent-assisted work, start with [DESIGN.md](DESIGN.md) and use `reference.html` for comparison.

## Change the tokens

Edit `tokens.json`, then run:

```sh
python build-theme.py
python check-contrast.py
```

The first regenerates `theme.css`, including the motion timings under `motion` and the zero durations under `reduced-motion`. The second fails if any pairing that DESIGN.md allows drops below WCAG 2.2 AA. Consumers of the finished stylesheet need no build step.
