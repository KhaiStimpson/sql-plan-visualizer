# Changelog

All notable changes to Sagaro PlanLens are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.1.1] - 2026-12-24

### Fixed

- PlanLens no longer closes when a second window is asked for while one is open, such as by pressing **Paste
  Showplan XML** twice quickly.
- An index that is disabled, or filtered to some of the rows, no longer hides a missing-index suggestion as if it
  covered it. The check says why such an index doesn't count, and the table details show both.
- The table details of the selected operator are read again when you change the server or database, and cleared
  when you disconnect. Before, they stayed those of the earlier server until you selected another operator.
- The missing-index check recognises an existing index that has the columns compared with `=` in another order.
  Before, PlanLens could suggest what was in effect the same index again.
- Columnstore indexes are named as such in the table details, not shown as an index with no keys.
- **Test connection** and **Save as profile** no longer change the server PlanLens uses. Before, closing the
  window with **Cancel** afterwards left the new server in use while the command bar showed the old one. Test
  also no longer deletes a saved password when **Remember password** isn't ticked, or adds to the recent list.
- On a partitioned table, the partition column is no longer listed as the first key of an index that doesn't
  have it as a key, so PlanLens doesn't suggest an index that is already there. Descending keys are marked.
- Missing-index suggestions are checked again when you choose a server or disconnect. Before, they kept the
  answer from when the plan was opened, even one from another server.
- The command bar shows the new server when capturing a plan from it fails.
- Query Store lists the plans again. It failed without a word as soon as there was one to list. The last run
  is shown in your own time zone, and any other problem reading the history is shown too.
- PlanLens no longer closes at startup when a saved profile's connection string has a setting the SQL client
  refuses, such as `Network Library`. The profile is left as it is, and saving or connecting with a string
  like that now says what is wrong.
- A settings file with the same setting in it twice uses the last one. Before, every setting went back to its
  default, and changing one failed. A setting with broken text in it is left out, and no longer stops the
  others from being saved.
- The command bar says **Server** and its name, not "Connected", once you choose a server. PlanLens connects
  each time it needs to, so choosing one never meant it could be reached.
- A connection string with settings that can't be used together, such as `Authentication=Active Directory
  Interactive` with a password, is now reported everywhere PlanLens connects. Before, **Test connection**
  stayed on "Connecting…".
- Table details are shown when you select an operator that uses an index or an alias. Before, PlanLens said the
  table was not found in the connected database.
- Table details and missing-index checks work for a table without a clustered index, which is marked as a
  heap. Before, nothing was shown and the check never finished. Any other problem reading them is shown too.
- A plan is no longer called clean when a check on it failed. PlanLens names the checks, and any part of
  the fix, steps or comparison, that couldn't finish, and writes the detail to `errors.log` in its data
  folder. Finding counts are left out of a comparison when a check failed on either plan.
- Theme and Reduced motion say so when they can't be saved, and go back to the saved choice. Before, the
  change was undone at the next launch without a word.
- A settings file that can't be read at startup is no longer replaced with the defaults by the next change.
- Saving, renaming or deleting a connection profile now says so when it fails. Before, a failed save
  still said "Saved".
- A connection profiles file that can't be read is no longer replaced by the next save, and a damaged
  one is copied to `connection-profiles.damaged.json` first. Recent connections are protected the same way.
- Renaming a profile to a name that is already in use now says so. Before, it said "Renamed".
- A saved password that can't be read, saved or deleted in Windows Credential Manager is now reported, and
  never stops you connecting. A failed save keeps the old password, a failed read no longer deletes the
  stored one, and a profile whose password can't be deleted is kept so you can try again.
- Loading a profile without a saved password clears the password field. Before, it kept the password of
  the profile you loaded before it.
- A profile saved from a connection string no longer has the password in `connection-profiles.json`. The
  password is kept in Windows Credential Manager if you tick **Remember password with the profile**, and
  left out if you don't. Passwords in profiles you already saved are moved there at the next start, and
  PlanLens tells you. A backup of the old file may still have them.
- A connection string that can't be read is no longer saved as a profile, because PlanLens can't tell
  whether it has a password in it. The error for one no longer quotes part of the password, and the copy
  kept of a damaged profiles file has no passwords in it.
- Deleting a profile in the connect window now deletes its saved password too, as Settings does. A password
  that another saved profile uses is kept, in both places.

## [0.1.0] - 2026-12-16

The first public release, under the name Sagaro PlanLens (formerly SQL Plan Visualizer). A portable,
self-contained ZIP for Windows 10 version 1809 or later, x64.

### Added

- **Open a plan** from a `.sqlplan` file, by drag and drop, from Showplan XML on the clipboard or from
  the command line. Three sample plans are included in `samples\`.
- **Capture a plan** from SQL Server: an estimated plan (`SET SHOWPLAN_XML ON`, the query is only
  compiled) or an actual plan (`SET STATISTICS XML ON`, the query runs). Connect with Windows, SQL or
  Microsoft Entra MFA authentication, or a connection string. Recent connections and named connection
  profiles are remembered, and a SQL login's password can be saved in Windows Credential Manager.
- **Fix view**, which opens first: one plain sentence on what is wrong, the change as a diff of your
  own SQL plus any index or statistics script, each labelled *Safe · query only* or *Changes the
  database*. Findings are grouped under the root cause that explains them, with a *Technical* voice
  one click away.
- **SQL rewrites** for non-sargable filters (`YEAR(col) = …`, `CAST(col AS date) = …`,
  `LEFT(col, n) = …`, `ISNULL(col, …) = …`), and a covering index built from a key lookup and the
  query's `ORDER BY`.
- **Apply and re-plan**: Apply puts the rewrite in the editor (one undo takes it back), runs any
  database script after a confirmation that names the server, and re-plans. A result card compares
  time, rows read, spills, memory and findings before and after, and says *Measured* only when both
  plans are actual plans.
- **What SQL Server does**: the plan read as numbered sentences in execution order, with the problem
  on each step.
- **Diagnostics** ranked by impact and confidence: spills, lookup storms, cardinality errors and where
  a row estimate first goes wrong, stale statistics, implicit conversions, parameter sniffing, cost
  model divergence and other common plan problems, with explanations and next steps.
- **Plan tree** with cost-weighted operators, the hot path, search, zoom, pan, collapsible subtrees and
  replay in execution order; a **flame view** by self time; operators **ranked** by subtree cost,
  operator cost, actual rows, elapsed time, self time, efficiency or estimate skew.
- **Operator inspector** with estimated versus actual rows, cost, CPU and I/O, timing, executions,
  warnings, predicates and output columns.
- **Missing-index suggestions** with impact scores and key and include columns, checked against
  existing indexes when connected.
- **SQL editor** backed by the T-SQL parser SSMS uses: highlighting, completions from keywords, the
  plan, the connected database and the diagnostics, typed parameter fields prefilled from the plan
  (including table-valued parameters), find and replace, formatting, and a map from the selected
  operator to the SQL clause it most likely came from. `Ctrl+Enter` re-plans the edited batch against
  a pinned baseline and shows the cost delta.
- **Query Store** history, an anti-pattern library, and **Compare** for two plans operator by operator,
  with regression baselines.
- Command palette (`Ctrl+K`), keyboard navigation (`G` chords, `J`/`K`, `Alt+←`/`Alt+→`, `F6`),
  Settings (`Ctrl+,`) with System, Light and Dark themes and reduced motion, and an About view with
  the version and commit.
- Settings, connection profiles, recent connections and the crash log in
  `%LOCALAPPDATA%\Sagaro\PlanLens`.

[Unreleased]: https://github.com/KhaiStimpson/sql-plan-visualizer/compare/v0.1.1...HEAD
[0.1.1]: https://github.com/KhaiStimpson/sql-plan-visualizer/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/KhaiStimpson/sql-plan-visualizer/releases/tag/v0.1.0
