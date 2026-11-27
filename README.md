# dsh-solidworks-plan
## Highlights

- **One plan, one call.** The model writes one millimetre-based plan; the plugin replays it through the typed SolidWorks COM API. A 9-feature bracket (plate, ring, 16 mm hole, 37 degree cross hole) builds in about 10 s with SolidWorks already open and about 30 s from a cold start (measured on SolidWorks 2025 SP5.0).
- **Cheap by construction.** Two compact tool schemas and one JSON line back. No screenshots, no per-click model turns, no retry loops, and the SolidWorks window is never touched.
- **Scoped to simple parts.** Extrude, cut (through-all both sides), revolve and angled reference planes: plates, brackets, links, bosses. The plan stays readable, so an engineer can keep editing the part in SolidWorks afterwards.


SolidWorks desktop automation for DSH agents: start the application, get a part
document open, and know the current state — without screenshots, COM retries, or
burned tokens.

Most agents drive SolidWorks the expensive way: try COM, take a screenshot, wait,
take another screenshot that is blocked by another window, retry the click, retry
COM again. This bundle replaces that loop with two skills and three deterministic
tools.

## What it adds

| Name | Kind | Cost |
| --- | --- | --- |
| `solidworks-startup` | skill | one catalog line; the body loads only when used |
| `solidworks-modeling` | skill | the modelling-plan reference and a worked example |
| `solidworks_status` | tool | read-only snapshot in under a second |
| `solidworks_ready` | tool | start + dismiss startup prompts + new part, one call |
| `solidworks_build` | tool | one mm-based modelling plan -> one part, one JSON line |

Both tools return one compact JSON line:

```json
{"state":"document-open","process":true,"title":"SOLIDWORKS Premium 2025 SP5.0 - [零件1 *]","pid":27916,"dialog":"none","detail":"a document is open","action":"created","template":"gb_part","elapsedSeconds":7.6}
```

`state` is one of `not-started`, `starting`, `shell-only`, `document-open`,
`template-dialog`, `blocked-dialog`, `error`.

## Why it is cheap

- **Text is the state.** The window title is classified structurally
  (`- [name]` means a document is open), so it works on localized installs and
  needs no pixels.
- **The waiting happens in PowerShell**, not in the model loop: poll the title
  every 800 ms up to a timeout, then report.
- **The process survives the tool call.** SolidWorks is launched through WMI
  (`Win32_Process.Create`), so it is not killed with the tool call's process
  tree.
- **No coordinates.** The template is picked through MSAA
  (`accDoDefaultAction` on `gb_part`), which ignores window z-order and DPI.
- **The knowledge is a skill**, so the pitfalls, constants, and one-shot rules
  cost one catalog line until an agent actually needs them.

## Requirements

- Windows 10/11, SolidWorks installed, PowerShell 5.1.
- Default executable `E:\sw2025\SOLIDWORKS\SLDWORKS.exe` — override per machine by
  editing `assets/scripts/sw-common.ps1` (`$script:SwDefaultExe`) or passing
  `-ExePath` to `sw-start.ps1` directly.

## Install

```
/plugin install C:\path\to\dsh-solidworks-plugin
```

or, from a registry spec once published: `/plugin install dsh-solidworks-plan`.

The bundle inserts one Cordis row (`solidworks`) that registers the skill
provider and the two tools in every session of the profile.

## Verify

Ask the agent `SolidWorks 现在什么状态` — it should call `solidworks_status` and
quote the title instead of taking a screenshot. Then `新建一个零件` — one
`solidworks_ready` call, about 8 seconds warm / 40 seconds cold.

## Notes

- The skill body is Chinese because the target installs are Chinese SolidWorks;
  the JSON fields are English and machine-oriented.
- All `.ps1` files are pure ASCII on purpose: Windows PowerShell 5.1 reads
  BOM-less scripts as ANSI and would mangle Chinese literals.
- Closing the welcome page, task panes, or add-ins changes the user's SolidWorks
  configuration; the skill tells the agent to ask before doing that.

## Publish

The package is a complete DSH bundle, so publishing is two steps:

1. `npm publish` (name `dsh-solidworks-plan`; bump the version for every release).
2. Add one entry for it to the curated list at
   [awesome-dsh-plugin](https://github.com/awesome-dsh-plugin/awesome-dsh-plugin) with a
   PR. The [dshmarket](https://dshmarket.com) catalog and the directory site ingest that
   list automatically, usually within a day. Do not PR the market app repository itself —
   it is not the plugin directory.

The icon (`icon.svg`), the localized title and description (`locale/en.json`,
`locale/zh.json`) and the detail page (`docs/DETAIL.md` + `docs/preview.svg`) are already
in the bundle, so the listing renders without extra work.

## License

MIT

## Build a part from a plan

`solidworks_build` replays a tiny millimetre-based modelling plan through the typed SolidWorks COM API and
answers with one compact JSON line, so a whole simple part costs one tool call instead of a screenshot loop:

```
closeall
new
plane top
sketch
rect -20 -10 20 10
close
extrude 10
face 0 20 0 0 -1 0
sketch
circle 0 0 0 8
close
cut both
verify
```

A plan opens exactly one document (`closeall` + one `new`; the driver rejects a second `new`), and `reset`
clears the current document so you can rebuild in place. The `solidworks-modeling` skill carries the full
command reference, a verified worked example (a link bracket with a 37 degree cross hole) and the failure
codes worth reading.

## Troubleshooting

If `dsh plugin add` fails with `schannel: next InitializeSecurityContext failed: CRYPT_E_NO_REVOCATION_CHECK`, the network cannot reach the certificate revocation list. Turn that check off for git once: `git config --global http.schannelCheckRevoke false`, then install again.
