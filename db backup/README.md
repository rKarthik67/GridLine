# PreconicAI database backup

This folder holds backups of the PreconicAI database (`preconicai`, PostgreSQL) and the scripts to make and restore them.

| File | What it is |
|---|---|
| `preconicai-<date-time>.dump` | Full backup with all data. Restore it with `Restore-PreconicAI.ps1` |
| `preconicai-<date-time>.sql` | The same backup as plain SQL, readable and runnable with `psql` |
| `preconicai-files-<date-time>.zip` | Uploaded documents and proposals (only made if there are any) |
| `Backup-PreconicAI.ps1` | Makes a new backup into this folder |
| `Restore-PreconicAI.ps1` | Restores a `.dump` into a new database |

## Restore (team members)

You need PostgreSQL 17 or newer on your PC.

1. In PowerShell, run (put in your repo path and the backup's date-time):

   ```powershell
   powershell -ExecutionPolicy Bypass -File "<their repo>\db backup\Restore-PreconicAI.ps1" -DumpFile "<their repo>\db backup\preconicai-<date-time>.dump"
   ```

   Example:

   ```powershell
   powershell -ExecutionPolicy Bypass -File "D:\PreconicAI\db backup\Restore-PreconicAI.ps1" -DumpFile "D:\PreconicAI\db backup\preconicai-20261104-2006.dump"
   ```

2. Enter your PostgreSQL `postgres` password when asked. The script creates the `preconicai` database, restores everything into it, and prints the schema version (should be **8**) and the number of projects.
   - If `preconicai` already exists, the script stops instead of overwriting it. Restore under another name with `-Database preconicai_copy`, or drop the old database first.
3. If there is a `preconicai-files-<date-time>.zip`, unzip it into `api\src\Preconic.Api\data`.
4. Start the API (`api\Start-Preconic-API.ps1`). <http://localhost:5080/api/health> should show `"db":"preconicai"` and `"schema":8`.

## Make a new backup

```powershell
powershell -ExecutionPolicy Bypass -File "<repo>\db backup\Backup-PreconicAI.ps1"
```

## Notes

- The backup contains everything: users and their password hashes, every project, prices and bidder details. Share it privately.
- A `.dump` restores on the same PostgreSQL version that made it, or a newer one.
