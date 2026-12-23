# Dataverse Migration Studio

An XrmToolBox tool for importing linked Excel and CSV files into Microsoft Dataverse without creating duplicates, for browsing and downloading any table with its files, and for copying data between environments. .NET Framework 4.8.

![Check shows every create and update before anything is written](https://raw.githubusercontent.com/samsiddiquiz/DataverseMigrationStudio/main/docs/images/check-before-after.png)

## Install

**From XrmToolBox:** open **Tool Library**, search for *Dataverse Migration Studio* and install it.

**From source:** close XrmToolBox, open PowerShell in this folder and run `.\Deploy.ps1`. If XrmToolBox keeps its data somewhere other than `%APPDATA%\MscrmTools\XrmToolBox`, run `.\Deploy.ps1 -PluginDir "<that folder>\Plugins"`. The script builds, runs the offline checks, backs up the previous DLL into `Backup\` and copies the new one.

Try every new project on a sandbox first.

## Screenshots

| | |
|---|---|
| ![Field mapping](https://raw.githubusercontent.com/samsiddiquiz/DataverseMigrationStudio/main/docs/images/mapping.png) | ![Check](https://raw.githubusercontent.com/samsiddiquiz/DataverseMigrationStudio/main/docs/images/check.png) |
| Field mapping: searchable fields, combined columns, fixed values, alternate keys | Check: new records, updates and problems, with the order of writes |
| ![Manual edits](https://raw.githubusercontent.com/samsiddiquiz/DataverseMigrationStudio/main/docs/images/manual-edits.png) | ![Browse records](https://raw.githubusercontent.com/samsiddiquiz/DataverseMigrationStudio/main/docs/images/browse.png) |
| Values edited by hand stay in the project | Browse any table with the files attached to each record |
| ![Run](https://raw.githubusercontent.com/samsiddiquiz/DataverseMigrationStudio/main/docs/images/run.png) | ![Copy environment](https://raw.githubusercontent.com/samsiddiquiz/DataverseMigrationStudio/main/docs/images/copy-environment.png) |
| Run: 12,451 changes, batched and retried | Copy environment: one package that keeps record IDs |

## Import

**Files.** Add `.xlsx` or UTF-8 `.csv` files. Each worksheet is one source, and its row and column counts are shown with a searchable preview. When connected, the tool asks for the destination table and suggests one from the sheet or file name.
- **Show current records** displays the records already in that table.
- **Reload and check** reads new versions of the same files and runs Check.
- Recent projects are listed on the start screen.

**Field mapping.** Select a column and choose its field from a searchable list.
- **Also send to another field** writes one column into two fields.
- **Add combined column** builds a value from other columns: `{FirstName} {LastName}`, `{FullName|word:1}` (first word), `{FullName|word:2+}` (the rest), `{FullName|word:last}`, or `{Address|part:2:,}` (second part split by a comma).
- **Translate values** maps codes to the values Dataverse expects, one `value = value` per line (for example `Y = Yes`, `KHI = Karachi`). It suggests the values found in the file.
- **Dates in the file are written as** reads `31/12/2026`, `12/31/2026`, Excel date numbers and other formats.
- **Add fixed value** writes the same value to every row, for example a status or a choice. For a lookup or Owner you choose the actual record from a searchable list read from Dataverse; Owner lists users and teams together. It can apply to new records only, or to updated records too.
- **Use alternate key** matches records with a key defined in Dataverse.
- **Keep record IDs from the file** creates missing records with the ID in the file.
- Special targets at the top of the field list:
  - **Attach the file as a note** and **Upload into file column**: the cell holds a file path, full or relative to the Excel file.
  - **Link through N:N**: the cell lists related records separated by `;`.
- Choice, multi-select choice (labels separated by `;`), yes/no, status, owner and customer fields are supported.

**Duplicates.** Tick **Match existing records by this column** on a unique column. A row that matches an existing record updates it, and a row without a match is created. If you tick nothing, Check picks a unique column (an alternate key first, then IDs, codes, email, then name) and says which one it picked. Duplicates within your files, and several Dataverse records with the same value, are reported instead of guessed.

**Check.** Reads the files and Dataverse, and writes nothing.
- Every row gets a result: **New record**, **Update existing**, **No change** or **Problem**.
- Updates show each change with its old and new value, for example `Main Phone: 555-0100 → 555-9999`. Values that already match are not written again. A row with nothing to change is skipped, so plug-ins and flows are not triggered for nothing.
- **Export report** saves an Excel workbook for review and sign-off, with three sheets: Summary, Rows (result, old and new values, record ID), and Order of writes.
- When a row cannot be written, rows that depend on it name the row they are waiting for.
- **Last changed in Dataverse** shows when and by whom each existing record was last changed (Modified On and Modified By), also in the exported report. It helps when a file is older than the data in Dataverse.
- Fields Dataverse only accepts on create (such as Import Sequence Number) are left out of updates, with a note on the row, instead of failing it.
- **Edit row** (or double-click a row, here or in the Files preview) changes values by hand. Choice fields offer their choices, and lookups open a list of the related Dataverse records. Tick the box to apply the same change to every row in the list, for example all rows filtered to one problem. Edited cells are shown in orange, kept in the project and applied every time the file is read. **Edits (N)** on the Files page removes them. After an edit, run Check again before Run.

**Run.** Shows every change, and asks once more before writing.
- **Parallel batches** (1–4) speed up large files.
- When Dataverse asks clients to slow down, the tool waits and tries again.
- Large files are looked up 200 values per query, not one row at a time.
- **Schedule** saves a script for Windows Task Scheduler (see Scheduled runs).

**History.** One line per change written: Created, Updated, Link set, File attached or N:N linked, with the record name and the result.
- **Open record** opens the record in Dynamics.
- **Undo last run** puts back the old values of updated records, then deletes the records the run created. Notes and files that were added stay.
- If a run stopped, **Continue where it stopped** checks again. Rows already written now match Dataverse and are skipped, so only the rest is written.
- Export the log before closing XrmToolBox.

## Data

**Browse records.** Any table, 250 records at a time, with **Load more** and **Load all**.
- **Columns…** chooses the columns and their order, including read-only ones.
- The panel on the right lists the files of the selected record: note attachments (also from portals), file and image columns, attachments of emails and other activities about the record, and documents on its SharePoint Documents tab. Open or download them one at a time or all at once. SharePoint files open in the browser; **Download all files** saves a shortcut for them.

**Download table.** Any table as an Excel workbook, with current records or as an empty template. **Add to Files** maps the workbook back to update those records by ID. Rows you add with an empty ID are created as new records.

**Copy environment.**
1. While connected to the source environment, choose the tables and click **Create copy package**. The package is a folder with one workbook per table and a project file.
2. Change the XrmToolBox connection to the target environment.
3. Click **Open package**, run Check, then Run.

Records keep their IDs, so lookups between the copied tables keep working. Those lookups are set after all records exist. Lookups to tables you did not copy, such as owner or currency, are left out because their IDs usually differ between environments.

## Scheduled runs

`Runner\` builds `DmsRunner.exe`, which runs a saved project without XrmToolBox: it reloads the files, checks them, writes only what changed, and saves a report and a log in a `Reports` folder.

```powershell
dotnet build Runner\Runner.csproj -c Release
setx DMS_RUNNER "C:\path\to\Runner\bin\Release\net48"
setx DMS_CONNECTION "AuthType=ClientSecret;Url=https://yourorg.crm.dynamics.com;ClientId=...;ClientSecret=..."
```

Use an application user with only the permissions the import needs, and keep the secret out of scripts. On the Run page, **Schedule** saves a `.cmd` file. Create a Windows Task Scheduler task that starts it.

The runner writes nothing if Check finds a problem (exit code 2), returns 3 if some writes failed, and returns 0 when everything went through. `DmsRunner run <project> --check-only` only produces the report.

## Limits

- Workbooks are read row by row, so sheets up to 2 GB of uncompressed data open (about 50,000 rows with 60 columns is roughly 300 MB). Very large tables use a lot of memory during Check; split them into several files if XrmToolBox becomes slow.
- Dates in user-local fields without a time zone are read as the computer's local time. Add `Z` for UTC, as in `2026-12-31T10:00:00Z`.
- A lookup is matched on one field. Every file for the same table must use the same key columns.
- Check cannot predict plug-ins, flows, business rules, permissions or duplicate rules on the server.
- Batches that went through stay written when a later one fails. Use **Continue where it stopped**, or **Undo last run**.
- Undo covers the last run of this session only. It does not remove notes, files or N:N links.
- Files in SharePoint are listed in Browse records and open in the browser, but they are not downloaded or imported.
- Deletes and status changes through dedicated messages are not supported.

## Build, test and release

Visual Studio 2022 with .NET desktop tools and the .NET 8 SDK. From this folder:

```powershell
dotnet build DataverseMigrationStudio.sln -c Release
dotnet Tests/bin/Release/net8.0/Checks.dll
```

The checks cover the file reader, the Excel writer, formulas and translations, the planner (keys, lookups, fixed values, before/after comparison, kept IDs, attachments) and simulated parallel writes. Copy only `bin\Release\net48\DataverseMigrationStudio.dll` into XrmToolBox, or use `Deploy.ps1`.

**Release.** `.\Pack.ps1` checks that the package version equals the assembly version, builds the plugin and the runner, runs the checks and writes the NuGet package and the runner zip to `artifacts\`. Pushing a tag such as `v1.2026.12.3` to GitHub does the same in GitHub Actions, publishes the package to nuget.org through Trusted Publishing (policy for `build.yml`, no API key) and creates a GitHub release.

## License

MIT. See [LICENSE](https://github.com/samsiddiquiz/DataverseMigrationStudio/blob/main/LICENSE).

## Feedback

Questions, bugs and ideas: [GitHub Issues](https://github.com/samsiddiquiz/DataverseMigrationStudio/issues).
