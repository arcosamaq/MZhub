# navisworks-mcp

An [MCP](https://modelcontextprotocol.io) server that lets Claude Desktop and Claude Code work with the project open in Autodesk Navisworks Manage: inspect the model, build search sets, create and run clash tests, group and review clashes, save viewpoints, and exchange clash matrices with Excel.

> "Create a search set for all mechanical equipment where the Item Type contains AHU."
> "Read coordination-matrix.xlsx, show me what you would create, then run the tests."
> "Group the open clashes in STR vs MEP by level, then by anything within half a metre."
> "Flip ARC vs MEP."

## Status

| Navisworks | State |
|---|---|
| Manage 2026 | Built and tested live, end to end, with the add-in loaded by the test host. Loading from the installed bundle is not tested yet |
| Manage 2025 | Targeted. **Not built or tested yet** |
| Manage 2024 | Targeted. **Not built or tested yet.** The core API members used were checked against the 2024 `Autodesk.Navisworks.Api.dll`; the Clash API was not available to check |
| Simulate | Untested. Clash tools cannot work because Clash Detective is Manage only |
| Freedom | Not supported; it has no automation API |

## Install

Needs Windows, Navisworks Manage, and the [.NET 10 SDK](https://dotnet.microsoft.com/download). In PowerShell, from this folder:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Close Navisworks, then:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

The script prints the line to add for Claude Code or Claude Desktop. Start Navisworks, open a project, and ask Claude whether Navisworks is connected. Remove everything by adding `-Uninstall` to that command.

## How it works

```
Claude  --STDIO/MCP-->  navisworks-mcp.exe  --named pipe-->  add-in inside Navisworks  -->  .NET API
```

- The pipe accepts only your Windows account, on this computer. No network port is opened.
- API calls run on the Navisworks main thread, as the API requires, one request at a time. Nothing starts while a dialog is open. **Navisworks is busy during a single long operation**, such as one large clash test; between tests it responds normally.
- A tool reports success only after the add-in has confirmed it, usually by reading the result back. `not_verified` means it could not; `timeout_outcome_unknown` means the answer never came.
- Deleting, overwriting files and bulk creation need a separate, explicit step.

## Tools

| Area | Tools |
|---|---|
| Connection | `get_connection_status` `connect_navisworks` |
| Model | `get_document_info` `get_model_tree` `get_model_statistics` `search_elements` `get_element_properties` `get_selection` `select_elements` `set_visibility` `set_appearance` `save_document` |
| Sets | `list_sets` `get_set` `create_search_set` `create_selection_set` `update_set` `manage_set` `export_sets` `import_sets` |
| Clash tests | `list_clash_tests` `create_clash_test` `edit_clash_test` `flip_clash_test` `manage_clash_test` `run_clash_tests` `get_clash_run` `cancel_clash_run` `preview_clash_tests` `create_planned_tests` `check_test_names` |
| Clash results | `get_clash_results` `update_clash_results` `group_clash_results` `ungroup_clash_results` |
| Excel | `preview_clash_matrix_from_excel` `create_excel_template` `export_clash_tests_to_excel` `export_clash_results_to_excel` |
| Viewpoints | `list_viewpoints` `set_camera` `set_section` `add_redlines` `save_viewpoint` `open_viewpoint` `comment_on_viewpoint` `manage_viewpoint` `create_clash_viewpoints` `save_view_image` |

### Naming tests

`CL-{DISCIPLINE_A}-{DISCIPLINE_B}[-{LEVEL}]-{TYPE}-{SEQ:000}` gives `CL-ARC-STR-L01-HARD-001`. Any token name works if you supply a value. Text in `[ ]` disappears when its token has no value.

### Excel

[examples/clash-matrix-template.xlsx](examples/clash-matrix-template.xlsx) shows both layouts: a **matrix** (`H 25mm`, `C 50mm`, `X`, blank for none) with a sheet mapping codes to sets, and a **list** with one test per row. Other headings, sheets and positions work too; Claude can pass the column names your workbook uses.

## Limits of the Navisworks API

Found by testing on Navisworks 2026:

- **Folders of clash tests cannot be created.** The API has a `ClashTestFolder` type but rejects it everywhere. Use naming instead.
- **After a flip**, stored results keep their original A/B order until the test is run again. Results, statuses and groups are kept.
- **Undo is not a safety net.** API transactions have no rollback, so edits to a test take a copy first and restore it if results would be lost.
- **Navisworks tags** (numbered redline tags) are not available through the API. Use redline text and comments.
- **Clash rules** are listed but cannot be edited here.
- Export of search sets skips sets whose search is limited to part of the model, because that part may not exist elsewhere.
- Element ids are valid only while the same files are loaded in the same order.
- Clash viewpoints colour element A red and B green, and can hide everything else.
- Clash levels come from the grid system, or from the level layer when the model has no grids.

## Development

```powershell
dotnet test tests\NavisworksMcp.Tests
```

This runs the logic, Excel and protocol tests; Navisworks is not needed. The live test opens its own hidden Navisworks on copies of Autodesk's sample models and never touches a session you have open:

```powershell
dotnet build src\NavisworksMcp.AddIn; dotnet build tests\NavisworksMcp.LiveHost; $env:NAVISWORKS_LIVE = '2026'; dotnet test tests\NavisworksMcp.Tests --filter Category=Live
```

| Project | Purpose |
|---|---|
| `src/NavisworksMcp.Core` | Search logic, naming, planning, clustering. No dependencies |
| `src/NavisworksMcp.AddIn` | The plug-in, .NET Framework 4.8, built once per release |
| `src/NavisworksMcp.Server` | The MCP server and Excel support, .NET 10 |
| `tests` | Tests, and the host for the private Navisworks |

To support another release, build with `-p:NavisworksVersion=<year>`, add it to `deploy/PackageContents.xml`, `build.ps1` and `Installations.cs`, and run the live test.

MIT licence. Not affiliated with Autodesk. Autodesk's assemblies are referenced from your installation and are not included.
