# Experimental Ginger export to Wasabi v2.8.5

**If you use two-factor authentication (2FA), turn it off in Ginger before exporting.** Sign in to Ginger, open **Settings** → **Security** and turn off **Two-factor authentication**. This affects all wallets on the active network, even if you only export one. Your wallet passphrase stays the same.

If you run the export while 2FA is enabled, Ginger writes a separate `.log` for each selected wallet explaining why it skipped the export. No new wallet `.json` is created. After turning off 2FA, close Ginger and run the same command again.

Keep Wasabi closed. In Ginger, open each wallet you want to export, wait for it to sync, then quit Ginger completely. With both apps closed, run one of these commands with the Ginger executable. The console executable `wassabeed` accepts the same arguments.

```powershell
wassabee --exportwasabi "My Wallet"
wassabee --exportwasabi
```

Use the wallet name without the extension. Omitting it exports all wallets on the active network. Ginger honors `--datadir=...` and `--network=...`. Backups are excluded.

The `export` folder in the Ginger data directory contains one pair per successfully exported wallet. On Windows the default folder is `%APPDATA%\GingerWallet\Client\export`. Repeated exports keep earlier files and add a suffix such as ` (2)`.

- Leave Ginger closed. In Wasabi, choose **Add Wallet → Import a wallet** and select `My Wallet.json`. Open the imported wallet and let it finish syncing. Wait for the balance and transaction history to appear. This file contains account keys, the encrypted secret for a hot wallet, and address labels. Automatic coinjoin starts disabled.
- Keep `My Wallet.log` for reference. It contains a JSON report, including each transaction ID whose labels cannot be fully restored from the receiving addresses, the first time Ginger saw it in UTC, the block height if confirmed, and only the missing labels. An empty `MissingLabels` list means all known transaction labels are covered.

Keep both files private. Labels are in plain text. The export only uses history available locally in Ginger. [Wasabi's transaction processor](https://github.com/WalletWasabi/WalletWasabi/blob/v2.8.5/WalletWasabi/Blockchain/TransactionProcessing/TransactionProcessor.cs#L197-L206) uses external receiving keys to populate history. Change labels remain on the key and do not appear on the outgoing payment row. Reused receiving addresses can safely carry only the labels shared by their payments in addition to the original address labels.

Mainnet and watch-only RegTest wallets are supported. A wallet that fails to export gets an error log if the folder is writable. Ginger continues with the remaining wallets. Exit code 1 indicates an error or no matching wallet.

## Copy missing transactions and labels after the import

**Experimental. Use at your own risk.** Only use `--copytowasabi` when Ginger and Wasabi run under the same operating system user profile on the same computer and Ginger has read and write access to Wasabi's data folder. Otherwise stop after the JSON import and keep the log.

1. With Ginger closed, open the imported wallet in Wasabi. Wait for this wallet to finish syncing and check its balance and history. Ginger can check the saved scan height against Wasabi's local filter index, but only Wasabi can check the network tip.
2. Quit Wasabi completely. Use **Quit** from the tray icon or application menu. Closing the window may leave it running. Stop any running Ginger or Wasabi daemon as well.
3. With both apps closed, back up the entire Wasabi data folder. The default is `%APPDATA%\WalletWasabi\Client` on Windows and `~/.walletwasabi/client` on macOS and Linux.
4. Keep both apps closed. Run Ginger's console executable for one wallet at a time. Use the original Ginger wallet name even if you renamed it in Wasabi.

   ```powershell
   wassabeed --copytowasabi "My Wallet"
   ```

5. Check the destination shown in the prompt against the folder you backed up. Type `yes` and press Enter to continue, or press Enter alone to cancel.
6. When the command finishes, reopen the same wallet in Wasabi and check the transaction labels. There is no need to import the JSON again.

Ginger leaves the imported wallet file and scan height unchanged. It adds missing transactions for the selected wallet and merges only the labels of existing transactions, including pending payments. Other wallets in Wasabi may share those transactions and see the merged labels. If a new transaction conflicts with an existing spend, the copy stops. If the operation is interrupted, restore the backup before using Wasabi.

For a custom data folder, `--datadir=...` selects the Ginger source. `--wasabidatadir=...` selects the Wasabi destination and takes precedence over `WASABI_DATADIR`.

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
dotnet run --project WalletWasabi.Daemon -- "--datadir=$test/Ginger" "--wasabidatadir=$test/Seeded" --copytowasabi Test
dotnet run --project $check "-p:WasabiRoot=$wasabi" -- "$test/Ginger" $export "$test/Seeded" direct
```

The import checks replay raw transactions offline and verify the resulting history and missing labels in the log. The seeded check simulates a completed scan. The direct check reopens that same wallet and checks the merged labels in the transaction history. For a watch-only wallet, use a fresh directory, append `RegTest` to the fixture command and add `--network=RegTest` to both Ginger commands.
