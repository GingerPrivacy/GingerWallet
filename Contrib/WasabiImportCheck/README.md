# Experimental Ginger export to Wasabi v2.8.5

**If you use two-factor authentication (2FA), turn it off in Ginger before exporting.** Sign in to Ginger, open **Settings** → **Security** and turn off **Two-factor authentication**. This affects all wallets on the active network, even if you only export one. Your wallet passphrase stays the same.

If you run the export while 2FA is enabled, Ginger writes a separate `.log` for each selected wallet explaining why it skipped the export. No new wallet `.json` is created. After turning off 2FA, close Ginger and run the same command again.

Sync and close Ginger. Run one of these commands with the Ginger executable. The console executable `wassabeed` accepts the same arguments.

```powershell
wassabee --exportwasabi "My Wallet"
wassabee --exportwasabi
```

Use the wallet name without the extension. Omitting it exports all wallets on the active network. Ginger honors `--datadir=...` and `--network=...`. Backups are excluded.

The `export` folder in the Ginger data directory contains one pair per successfully exported wallet. On Windows the default folder is `%APPDATA%\GingerWallet\Client\export`. Repeated exports keep earlier files and add a suffix such as ` (2)`.

- Open **Import Wallet** in Wasabi and select `My Wallet.json`. Let Wasabi sync. This file contains account keys, the encrypted secret for a hot wallet, and address labels. Automatic coinjoin starts disabled.
- Keep `My Wallet.log` for reference. It contains a JSON report, including each transaction ID whose labels cannot be fully restored from the receiving addresses, the first time Ginger saw it in UTC, the block height if confirmed, and only the missing labels. An empty `MissingLabels` list means all known transaction labels are covered.

Keep both files private. Labels are in plain text. The export only uses history available locally in Ginger. [Wasabi's transaction processor](https://github.com/WalletWasabi/WalletWasabi/blob/v2.8.5/WalletWasabi/Blockchain/TransactionProcessing/TransactionProcessor.cs#L197-L206) uses external receiving keys to populate history. Change labels remain on the key and do not appear on the outgoing payment row. Reused receiving addresses can safely carry only the labels shared by their payments in addition to the original address labels.

Mainnet and watch-only RegTest wallets are supported. A wallet that fails to export gets an error log if the folder is writable. Ginger continues with the remaining wallets. Exit code 1 indicates an error or no matching wallet.

## Copy one wallet directly to Wasabi

**Experimental. Use at your own risk.** Sync Ginger, close both apps and back up the entire Wasabi data folder. Run Ginger's console executable from a terminal.

```powershell
wassabeed --copytowasabi "My Wallet"
```

The wallet name is required. Check the destination shown in the prompt before answering `y` or `yes`. Ginger uses Wasabi's default data folder unless `WASABI_DATADIR` or the explicit `--wasabidatadir=...` option specifies another folder. The `--datadir=...` option selects the Ginger source.

Ginger places the JSON in Wasabi's wallet folder and writes the log in Ginger's `export` folder. It refuses to overwrite an existing wallet. It adds missing transactions for the selected wallet and merges only the labels of existing transactions, including pending payments. Other wallets in Wasabi may share those transactions and see the merged labels. If a new transaction conflicts with a spend already in Wasabi, the copy stops.

Open Wasabi and let it finish syncing before checking the balance. The wallet starts at `Height = 0`. Use a current, trusted Ginger profile because Wasabi loads the copied records before rescanning. If the copy is interrupted, the databases and wallet file can be out of sync. Restore the backup before using Wasabi.

## Offline compatibility check

Use an unchanged [Wasabi v2.8.5 checkout](https://github.com/WalletWasabi/WalletWasabi/tree/v2.8.5) at commit `86ea7242ca218c1d576db2756bb22dc165cc7325`. Run from the Ginger checkout. The fixture and verifier use separate assemblies and synthetic wallets.

```powershell
$wasabi = (Resolve-Path ../WalletWasabi).Path
$test = Join-Path ([System.IO.Path]::GetTempPath()) ([System.IO.Path]::GetRandomFileName())
$check = "Contrib/WasabiImportCheck"
dotnet run --project "$check/Fixture" -- "$test/Ginger"
dotnet run --project WalletWasabi.Daemon -- "--datadir=$test/Ginger" --exportwasabi Test
$export = "$test/Ginger/export/Test.json"
dotnet run --project $check "-p:WasabiRoot=$wasabi" -- "$test/Ginger" $export "$test/Fresh"
dotnet run --project $check "-p:WasabiRoot=$wasabi" -- "$test/Ginger" $export "$test/Seeded" seeded
dotnet run --project WalletWasabi.Daemon -- "--datadir=$test/Ginger" "--wasabidatadir=$test/Direct" --copytowasabi Test
dotnet run --project $check "-p:WasabiRoot=$wasabi" -- "$test/Ginger" $export "$test/Direct" direct
```

The import checks replay raw transactions offline and verify the resulting history and missing labels in the log. The direct check opens the installed wallet and builds its history from the copied databases. For a watch-only wallet, use a fresh directory, append `RegTest` to the fixture command and add `--network=RegTest` to both Ginger commands.
