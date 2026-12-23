# Sagaro PlanLens

[![Proudly Vibe Coded - Molten Ember](https://vibecoded.fyi/badges/flat/main/proudly-vibe-coded-molten-ember.svg)](https://vibecoded.fyi/)

**Why did SQL Server run a key lookup 50,000 times?** PlanLens connects the operators in an execution plan to the SQL that produced them. It ranks likely causes, shows the evidence and suggests query edits or index changes you can review.

[PlanLens on Sagaro](https://sagaro.stimpson.dev/planlens/) · [Download for Windows x64](https://github.com/KhaiStimpson/sql-plan-visualizer/releases/latest) · [Open your own plan](#open-or-capture-a-plan) · [Keyboard shortcuts](#keyboard) · [Build from source](#build-a-standalone-copy)

![Sagaro PlanLens showing a query plan with the selected operator and its ranked findings](docs/app-overview.png)

## Install

PlanLens runs on Windows 10 version 1809 or later (x64). It is a portable app: nothing is installed.

1. Download `SagaroPlanLens-<version>-win-x64-portable.zip` from the [latest release](https://github.com/KhaiStimpson/sql-plan-visualizer/releases/latest).
2. Extract the whole ZIP. It holds one `SagaroPlanLens` folder. The .NET and Windows App SDK runtimes are included.
3. Run `PlanLens.exe` from that folder.

Windows SmartScreen may warn about an unrecognised app the first time, because the build isn't code-signed. Choose **More info** > **Run anyway**. To remove PlanLens, delete the folder, and `%LOCALAPPDATA%\Sagaro\PlanLens` if you also want its [settings](#settings-and-data) gone.

## Try the sample plan

Open `samples\nested-loop-lookup-storm.sqlplan` from the extracted folder (**Open**, or drag it onto the window). You don't need SQL Server for this.

From a clone of this repository instead, install the .NET 10 SDK named in [`global.json`](global.json) and run:

```powershell
dotnet run --project src/SqlPlanViz -- samples/nested-loop-lookup-storm.sqlplan
```

1. Read the proposed change in **Fix**, then switch to the plan tree.
2. Select **Index Seek**. SQL Server estimated 5 rows and returned 50,000.
3. Follow **Nested Loops** to **Key Lookup**. The lookup ran once per row, so even a cheap operation added up. Inspect the columns it fetched before deciding whether to extend the index.

You can explore saved plans offline. To measure a rewrite, connect to a test database and capture an actual plan. **An actual capture runs the SQL.** An estimated plan only compiles it.

## Explore a plan

- Explore an interactive, cost-weighted operator tree.
- Rank operators by subtree cost, operator cost, actual rows, elapsed time, self time, efficiency, or estimate skew.
- Surface spills, lookup storms, cardinality errors, stale statistics, implicit conversions, parameter sniffing, and other common plan problems.
- See findings ranked by impact and confidence, with explanations and suggested next steps.
- Inspect estimated versus actual rows, cost, timing, predicates, output columns, and operator warnings.
- Review missing-index suggestions and avoid presenting unchecked DDL when no live database connection is available.
- Map a selected operator back to the SQL clause it most likely represents, highlighted and scrolled into view — from the parse tree where the batch parses, and from clause scoring where it does not.
- Edit the query in place and re-plan it against the live connection, with syntax highlighting, completions, typed parameter fields, and on-demand reformatting that one undo takes back.
- See whether an edit helped: a cost delta bar against a pinned baseline, gutter marks and inline annotations on the lines that moved, and the plan canvas recoloured by delta.
- Search, zoom, pan, collapse subtrees, focus the hot path, and replay operators in execution order.
- Switch views from the left rail: Fix, the plan tree (or its flame view), operators ranked by self time, Query Store history, the anti-pattern library and Compare. Every plan opened or captured in the session is listed under it, and Settings sits at its foot.
- Reach any command, view or operator from the command palette (`Ctrl+K`), and move around from the keyboard (see [Keyboard](#keyboard)).
- Compare two plans operator by operator in the Compare view, and save regression baselines for later checks.
- Follow the Windows theme or pin light or dark, and reduce motion, in Settings (`Ctrl+,`). The interface uses the [Gauge](docs/design/gauge/) design system.

## Review a proposed fix

The Fix view opens first. It says in one plain sentence what is wrong and hands you the change: a diff of your own SQL, plus any index or statistics script, each labelled *Safe · query only* or *Changes the database*.

![Fix view: a plain verdict, the date-filter rewrite as a diff of line 4, and the covering index script](docs/screenshots/sagaro-ui/fix-light.png)

- **One cause, not thirteen findings.** Findings are grouped under the root cause that explains them, with shares of time that add up. The plan's own words are one click away under *Technical*.
- **Exact edits.** Non-sargable filters (`YEAR(col) = 2024`, `CAST(col AS date) = …`, `LEFT(col, n) = …`, `ISNULL(col, …) = …`) are rewritten in place, and a covering index is built from the lookup and the query's `ORDER BY`.
- **Apply and re-plan.** One click puts the rewrite in the editor (one undo takes it back), runs any database scripts after a confirmation that names the server, and re-plans.
- **Proof.** A result card compares the plan before and after the change: time, rows read, spills, memory and findings. It says *Measured* only when both are actual plans; *Measure* runs the query for real.
- **Steps.** *What SQL Server does* reads the plan as numbered sentences in execution order, with the problem on each step, and the steps after the change beneath.

![Measured result after applying the fix on SQL Server: 98× faster, rows read down from 53k to 3,047](docs/screenshots/fix-first/14-result-measured-light.png)

## Operator details

Select a finding or operator to see the evidence behind it. The inspector's Operator view combines row-estimate accuracy, cost, CPU and I/O, runtime timing, executions, warnings, predicates, and output columns.

![Selected Sort operator with row estimates, cost, timing, and tempdb spill details](docs/operator-details.png)

## Index suggestions

Missing-index recommendations are collected in one place with impact scores and key/include columns. When connected to SQL Server, suggestions can be checked against existing indexes before generating DDL.

![Index suggestions for the sample execution plan](docs/index-suggestions.png)

## Keyboard

| Keys | Action |
| --- | --- |
| `Ctrl+K` | Command palette: every command, view and operator |
| `Ctrl+,` | Settings |
| `G`, then a letter | Go to a view: `F` Fix, `P` Plan tree, `R` Ranked, `Q` Query Store, `A` Anti-patterns, `C` Compare, `S` Settings |
| `J` / `K` | Next / previous finding or row in the current view |
| `Alt+←` / `Alt+→` | Back / forward through the operators you selected |
| `F6` / `Shift+F6` | Move between the rail, the view, the inspector and the SQL editor |
| `Esc` | Close the palette, a menu, or the inspector sheet; leave Settings |
| `Ctrl+Enter` | Re-plan the edited SQL |
| `Shift+Alt+F` | Format the SQL |

Letters never act while you are typing in a field or the SQL editor. On the plan canvas, arrows move between operators, `+` / `-` zoom, `0` or `F` fits the plan, and `/` searches.

Below 1200 pixels wide the inspector becomes a sheet over the right of the window; pick an operator, or use the inspector button in the view's header, to open it.

## Open or capture a plan

The app accepts SQL Server `.sqlplan` files and Showplan XML in several ways:

- Open a file.
- Drag a plan onto the window.
- Paste Showplan XML from the clipboard.
- Pass a plan path on the command line.
- Connect to SQL Server and capture an actual or estimated plan.
- Edit the SQL in the editor pane and press `Ctrl+Enter` to compile the edited batch.

Actual-plan capture uses `SET STATISTICS XML ON`. Estimated-plan capture uses `SET SHOWPLAN_XML ON`, so the query is compiled without being executed. If you choose to remember a SQL login, PlanLens saves the password in Windows Credential Manager.

## Edit the query and watch the plan move

The SQL pane is a full T-SQL editor rather than a read-only view. It is drawn natively, with no
embedded browser, and is backed by the same parser SSMS uses.

- Syntax highlighting, undo that groups by word, multi-caret-free selection, and IME input.
- Completions from four sources that degrade independently: T-SQL keywords, the objects named
  by the loaded plan, the connected database's real schema, and the diagnostics layer — which
  offers missing-index columns, a SARGable rewrite of a non-sargable predicate, and the
  explicit column list that replaces `SELECT *`.
- Parameters are worked out from the batch, typed from the plan's own `ParameterList`,
  prefilled with the values the plan was captured for, and written into a `DECLARE` prelude at
  capture time. Table-valued parameters get a row grid shaped by their table type.
- `Ctrl+Enter` compiles the edited batch and swaps in the new plan. Compile errors are
  reported on the editor line they belong to, not the line of the generated batch.
- Every re-plan is diffed against a pinned baseline, so improvements accumulate across many
  edits instead of being measured against the previous attempt.

Highlighting, completions from the plan, and parameter prefill all work from a `.sqlplan` file
with nothing connected. Only re-planning needs a server.

Running the batch for real — the only way to get measured row counts and timings — is opt-in
behind a confirmation that names the connected server and every modifying statement it found.

## Run locally

To start with an empty workspace, use the [same prerequisites as the sample](#try-the-sample-plan) and run the project without a file argument.

```powershell
dotnet run --project src/SqlPlanViz
```

## Settings and data

PlanLens keeps its settings in `%LOCALAPPDATA%\Sagaro\PlanLens\settings.json` (theme, reduced
motion and the inspector width), next to saved connection profiles, recent connections and the
crash log. Saved passwords are in Windows Credential Manager under "Sagaro PlanLens".
If the profiles or recent connections file is damaged, PlanLens keeps a copy beside it, such as
`connection-profiles.damaged.json`, before it writes a new one. Passwords are left out of the copy.

A profile saved from a connection string is saved without its password. Tick **Remember password with
the profile** to keep the password in Credential Manager; otherwise you type it when you load the
profile.

**Version 0.1.0 saved the whole connection string, password included.** PlanLens now moves those
passwords to Credential Manager when it starts, and tells you. If a backup or a copy of the old
`connection-profiles.json` could have been seen by someone else, change the password on the server.

**Upgrading from an earlier version:** your theme carries over, but saved connections start
fresh, so enter them again once. The old `%LOCALAPPDATA%\SqlPlanViz\` folder and any `SqlPlanViz`
entries in Credential Manager are left alone; you can delete them.

**If PlanLens says part of its analysis couldn't finish,** the detail is in `errors.log` in the same
folder.

## Build a standalone copy

To build from source instead of downloading a release, publish a self-contained Windows build:

```powershell
dotnet publish src/SqlPlanViz -c Release -o dist
```

Run `dist/PlanLens.exe` on the target machine. The publish folder includes the Windows App SDK runtime, so an installer is not required.

Releases are built by [`.github/workflows/release.yml`](.github/workflows/release.yml) when a `v*.*.*` tag is pushed on main. The version lives in [`Directory.Build.props`](Directory.Build.props), and the tag must match it. See the [changelog](CHANGELOG.md).

The executable is `PlanLens.exe`. The project, solution and code namespace keep their older `SqlPlanViz` name: you never see it, and renaming it would be churn with no benefit.

## Gauge check

The app's look comes from the Gauge design kit, vendored unmodified in `docs/design/gauge/` at
the commit named in `docs/design/gauge/GAUGE_COMMIT`. The XAML and Win2D colour, radius and
motion values are generated from its `tokens.json`; never edit `GaugeTheme.xaml`,
`GaugeTokens.cs` or `GaugeMotion.cs` by hand.

```powershell
python tools/gauge/generate_tokens.py                          # regenerate after a kit update
pwsh tools/gauge/gauge-check.ps1 -KitPath ..\gauge-design-kit   # drift, contrast, literal colours, unknown tokens, old names
```

The check fails on a vendored file that differs from the pinned kit commit, generated output that
is out of date, a contrast pairing below WCAG 2.2 AA, a literal colour in app XAML or C#, a Gauge
resource the kit doesn't define, or a retired product name. It also warns about font sizes off
the kit's scale. CI runs it with `-SkipKitDrift`, because the kit repository is private.

To update Gauge: copy the kit files at the new commit into `docs/design/gauge/`, write the commit
to `GAUGE_COMMIT`, regenerate, run the check, and fix whatever it reports.

To refresh the screenshots in `docs/screenshots/sagaro-ui/` and the README's images, build the
app and run `pwsh tools/screenshots/sagaro-ui.ps1`. It uses the bundled sample plans and a
throwaway settings folder, and drives the app through UI Automation.

## Code rules

Every project references [Sagaro Rules](https://github.com/KhaiStimpson/sagaro-rules) and its [Essentials pack](https://github.com/KhaiStimpson/sagaro-rules/blob/main/packs/Sagaro.Rules.Essentials/README.md) from [`Directory.Build.props`](Directory.Build.props). They run in the build and the IDE, never ship with the app, and a new finding fails the build. Test code isn't checked.

| Rule | Don't | Instead |
|---|---|---|
| SR5000 | Read the system clock (`DateTime.UtcNow` and similar) | Inject a `TimeProvider`, or take the time as a parameter |
| SR5010 | Call `Thread.Sleep` | Await `Task.Delay`, or wait for the event |
| SR5011 | Block on a task (`.Result`, `.Wait()`) | Await it |
| SR5020 | Create an `HttpClient` | Share one |
| SR5030 | Write to the console, in the desktop app only | Show it in the app |

**To allow one line,** say why:

```csharp
#pragma warning disable SR5000 // The crash handler needs the real time.
...
#pragma warning restore SR5000
```

**There is no baseline:** every finding fails the build. Don't add one. Fix the finding, or allow the line.

```powershell
dotnet restore
dotnet tool restore
dotnet sagaro-rules list                       # the rules, and where each one runs
dotnet sagaro-rules check                      # the findings, without a build
```

Code style is in [`.editorconfig`](.editorconfig). Every warning fails the build (`TreatWarningsAsErrors`), and so do the rules marked `error` there, including explicit types instead of `var`, braces and formatting. `dotnet format` fixes most of them. [`global.json`](global.json) pins the SDK to .NET 10, here and in CI, so a new major version can't add rules and break the build. The SDK analyzers run at `latest-recommended`. The few of their rules that stay suggestions are listed there with the reason, such as CA1031 (catching general exceptions) and CA1849 (blocking calls in async code), where a fix can change behaviour.

Text files are LF in every checkout, on Windows too ([`.gitattributes`](.gitattributes)). A checkout from before that rule still has CRLF files, and the build reports IDE0055 on them. Commit your changes, then refresh it once:

```powershell
git rm -r -q --cached .
git reset --hard
```

## Technology

PlanLens is built with WinUI 3, .NET 8, Win2D, CommunityToolkit.Mvvm, and Microsoft.Data.SqlClient.

For implementation and design details, see the [technical design document](docs/tdd.md).

## License

PlanLens is released under the [MIT License](LICENSE).
