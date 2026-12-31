using NBitcoin;
using System.IO;
using System.Linq;
using System.Text.Json;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Services;

namespace WalletWasabi.Wallets;

/// <summary>Exports Ginger wallets for Wasabi v2.8.5's native wallet importer.</summary>
public sealed class WasabiWalletExport(string dataDir, Network network)
{
	private readonly WasabiTransactionHistory _history = new(dataDir, network);
	private readonly string _output = Path.Combine(dataDir, "export");

	public string Export(string walletFile, string? wasabiDataDir = null)
	{
		var name = Path.GetFileNameWithoutExtension(walletFile);
		Directory.CreateDirectory(_output);
		var path = Path.Combine(_output, name);
		for (int i = 2; Path.Exists(path + ".json") || Path.Exists(path + ".log"); i++)
		{
			path = Path.Combine(_output, $"{name} ({i})");
		}

		using var log = CreateFile(path + ".log");
		try
		{
			var (wallet, keys) = ReadWallet(walletFile);
			var (transactions, labeled, missing) = _history.ApplyLabels(keys);
			using var wasabiLock = wasabiDataDir is null ? null : LockWasabi(wasabiDataDir);
			var destination = wasabiDataDir is null ? path + ".json" : FindImportedWallet(wasabiDataDir, wallet);
			JsonSerializer.Serialize(log, new
			{
				Wallet = name,
				Network = network.Name,
				CopiedToWasabi = wasabiDataDir is not null,
				ExportedAtUtc = DateTimeOffset.UtcNow,
				Transactions = transactions.Length,
				LabeledTransactions = labeled,
				MissingLabels = wasabiDataDir is null ? missing : []
			}, KeyManager.JsonOptions);
			log.Flush();

			if (wasabiDataDir is not null)
			{
				// Wasabi owns the imported wallet and its scan height. Only update the transaction stores.
				new WasabiTransactionHistory(wasabiDataDir, network).Merge(transactions);
				return destination;
			}

			var temp = Path.Combine(_output, Path.GetRandomFileName());
			var stream = CreateFile(temp);
			try
			{
				using (stream)
				{
					WriteWallet(stream, wallet, keys);
				}

				File.Move(temp, destination);
			}
			catch
			{
				File.Delete(temp);
				throw;
			}

			return destination;
		}
		catch (Exception ex)
		{
			// Parsing errors can contain private wallet data.
			var error = ex switch
			{
				InvalidDataException => ex.Message,
				JsonException => "Invalid wallet or attributes file.",
				_ => ex.GetType().Name
			};
			log.SetLength(0);
			JsonSerializer.Serialize(log, new { Wallet = name, Network = network.Name, Error = error }, KeyManager.JsonOptions);
			throw;
		}
	}

	private static FileStream LockWasabi(string directory)
	{
		if (!Directory.Exists(directory))
		{
			throw new InvalidDataException("Wasabi data folder not found. Import and sync this wallet in Wasabi first.");
		}

		try
		{
			// Hold the same lock as Wasabi v2.8.5's SingleInstanceChecker throughout the merge.
			return new FileStream(Path.Combine(directory, ".wasabi-lock"), FileMode.CreateNew, FileAccess.ReadWrite,
				FileShare.None, 1, FileOptions.DeleteOnClose);
		}
		catch (IOException ex)
		{
			throw new InvalidDataException("Cannot lock the Wasabi data folder. Close Wasabi before copying.", ex);
		}
	}

	private string FindImportedWallet(string directory, KeyManager wallet)
	{
		var folder = Path.Combine(directory, WalletDirectories.WalletsDirName, network == Network.Main ? "" : network.Name);
		var segwit = wallet.SegwitExtPubKey.GetWif(Network.Main).ToWif();
		var taproot = wallet.TaprootExtPubKey?.GetWif(Network.Main).ToWif();

		// The user may have picked a different name in Wasabi. A fingerprint alone is not unique.
		foreach (var file in Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.json") : [])
		{
			using var stream = File.OpenRead(file);
			using var json = JsonDocument.Parse(stream);
			var root = json.RootElement;
			if (root.GetProperty("ExtPubKey").GetString() != segwit ||
				(taproot is not null && (!root.TryGetProperty("TaprootExtPubKey", out var tr) || tr.GetString() != taproot)))
			{
				continue;
			}

			var state = root.GetProperty("BlockchainState");
			if (state.GetProperty("Network").GetString() == network.Name)
			{
				WasabiTransactionHistory.CheckSync(directory, network, state.GetProperty("Height").GetString());
				return file;
			}
		}

		throw new InvalidDataException("No matching wallet in Wasabi. Import the exported JSON and let the wallet finish syncing first.");
	}

	private (KeyManager Wallet, HdPubKey[] Keys) ReadWallet(string walletFile)
	{
		// Export runs before Ginger initializes the 2FA service.
		if (File.Exists(Path.Combine(Path.GetDirectoryName(walletFile)!, TwoFactorAuthenticationService.SecretFileName)))
		{
			throw new InvalidDataException("No Wasabi wallet JSON was created because two-factor authentication (2FA) is enabled in Ginger. " +
				"In Ginger, open Settings, select Security and turn off two-factor authentication for all wallets on this network. " +
				"Close Ginger and run the export again.");
		}

		var wallet = KeyManager.FromFile(walletFile, secret: null, ignoreInvalidAttributes: false);
		if (wallet.GetNetwork() != network)
		{
			throw new InvalidDataException("Wallet network does not match the active network.");
		}

		// Ginger encrypts with Network.Main even on RegTest. Wasabi unlocks with the wallet's network.
		// The clients also use different testnets (Ginger uses testnet3, Wasabi uses testnet4).
		if (network != Network.Main && !(network == Network.RegTest && wallet.IsWatchOnly))
		{
			throw new InvalidDataException("This export supports mainnet wallets and watch-only RegTest wallets.");
		}

		if (wallet.IsWatchOnly ? wallet.ChainCode is not null : wallet.ChainCode is not { Length: 32 })
		{
			throw new InvalidDataException("Inconsistent wallet secret and chain code.");
		}

		// A mismatched .attr file can add keys from another wallet to the cache.
		var keys = wallet.GetKeys().ToArray();
		if (!keys.All(wallet.CanDerive))
		{
			throw new InvalidDataException("The saved keys do not match this wallet's accounts.");
		}

		return (wallet, keys);
	}

	private static FileStream CreateFile(string path)
	{
		var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
		if (!OperatingSystem.IsWindows())
		{
			options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
		}

		return new FileStream(path, options);
	}

	// Match Wasabi's KeyManager.Decoder explicitly. Never serialize Ginger-only attributes or enable automatic spending.
	private static void WriteWallet(Stream stream, KeyManager wallet, HdPubKey[] keys) =>
		JsonSerializer.Serialize(stream, new
		{
			wallet.EncryptedSecret,
			wallet.ChainCode,
			wallet.MasterFingerprint,
			ExtPubKey = wallet.SegwitExtPubKey,
			wallet.TaprootExtPubKey,
			wallet.MinGapLimit,
			AccountKeyPath = wallet.SegwitAccountKeyPath,
			wallet.TaprootAccountKeyPath,
			BlockchainState = new { Network = wallet.GetNetwork().Name, Height = "0" },
			wallet.PreferPsbtWorkflow,
			AutoCoinJoin = false,
			wallet.PlebStopThreshold,
			wallet.AnonScoreTarget,
			wallet.RedCoinIsolation,
			DefaultReceiveScriptType = wallet.DefaultReceiveScriptType switch
			{
				ScriptPubKeyType.Segwit => "Segwit",
				ScriptPubKeyType.TaprootBIP86 => "Taproot",
				_ => throw new NotSupportedException("Unsupported receive script type.")
			},
			wallet.ExcludedCoinsFromCoinJoin,
			HdPubKeys = keys
		}, KeyManager.JsonOptions);
}
