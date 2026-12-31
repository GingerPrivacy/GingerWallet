using NBitcoin;
using System.Text.Json;
using WalletWasabi.Blockchain.Analysis.Clustering;
using WalletWasabi.Blockchain.BlockFilters;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.Helpers;
using WalletWasabi.Models;
using WalletWasabi.Services;
using WalletWasabi.Stores;
using WalletWasabi.Wallets;

// Only the direct check opens a profile already populated by Ginger.
if (args is not ([_, _, _] or [_, _, _, "seeded" or "direct"]))
{
	throw new ArgumentException("Expected <fixture-directory> <export.json> <test-profile> [seeded|direct].");
}

var (fixture, export, profile) = (args[0], args[1], args[2]);
var seeded = args is [_, _, _, "seeded"];
var direct = args is [_, _, _, "direct"];
var network = File.Exists(Path.Combine(fixture, "Wallets", "RegTest", "Test.json")) ? Network.RegTest : Network.Main;
var raw = File.ReadAllLines(Path.Combine(fixture, "raw.txt")).Select(hex => Transaction.Parse(hex, network)).ToArray();
using var json = JsonDocument.Parse(File.ReadAllBytes(export));
if (json.RootElement.TryGetProperty("GingerTransactionLabels", out _) || json.RootElement.TryGetProperty("GingerTransactions", out _))
{
	throw new InvalidDataException("The native wallet contains Ginger transaction data.");
}

using var report = JsonDocument.Parse(File.ReadAllBytes(Path.ChangeExtension(export, ".log")));
var log = report.RootElement;
var missing = log.GetProperty("MissingLabels").EnumerateArray().ToDictionary(entry => entry.GetProperty("TransactionId").GetString()!);
if (raw.Length != 4 || log.GetProperty("Wallet").GetString() != "Test" || log.GetProperty("Network").GetString() != network.Name ||
	log.GetProperty("Transactions").GetInt32() != 3 || log.GetProperty("LabeledTransactions").GetInt32() != 3 ||
	missing.Count != 2 || !HasMissingLabel(1, 800001, "Bob") || !HasMissingLabel(2, null, "Carol"))
{
	throw new InvalidDataException("Expected only the two outgoing labels in the export log.");
}

bool HasMissingLabel(int index, int? height, string label) =>
	missing.TryGetValue(raw[index].GetHash().ToString(), out var entry) &&
	entry.GetProperty("FirstSeenUtc").GetDateTimeOffset().Offset == TimeSpan.Zero &&
	entry.GetProperty("BlockHeight").Deserialize<int?>() == height &&
	entry.GetProperty("Labels").EnumerateArray().Select(item => item.GetString()).SequenceEqual([label]);

if (direct)
{
	var folder = Path.Combine(profile, "Wallets", network == Network.Main ? "" : network.Name);
	using var installed = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "Imported.json")));
	if (Directory.EnumerateFiles(folder, "*.json").Count() != 1 ||
		installed.RootElement.GetProperty("ExtPubKey").GetString() != json.RootElement.GetProperty("ExtPubKey").GetString())
	{
		throw new InvalidDataException("Expected only the previously imported synthetic wallet.");
	}
}
else if (Path.Exists(profile))
{
	throw new InvalidOperationException("The import check requires a new profile.");
}

var paths = new WalletDirectories(network, profile);
using var store = new AllTransactionStore(Path.Combine(profile, "BitcoinStore", network.Name), network);
await store.InitializeAsync();
if (seeded)
{
	store.AddOrUpdate(new SmartTransaction(raw[0], new Height.ChainHeight(800000), new uint256(1UL), labels: new LabelsArray("Local")));
}

// Discover the installed or imported wallet through Wasabi's normal startup path.
using var worker = Workers.Spawn("Offline", Workers.EventDriven(Unit.Instance, CpfpInfoUpdater.CreateForRegTest()));
var factory = Wallet.CreateFactory(network, null!, store, null!, null!,
	new ServiceConfiguration(Money.Satoshis(500)), null!, new EventBus(), new CpfpInfoProvider(worker));
if (!direct)
{
	var imported = await ImportWalletHelper.ImportWalletAsync(new WalletManager(network, paths, factory), "Imported", export);
	imported.ToFile();
}

using var wallet = new WalletManager(network, paths, factory).GetWalletByName("Imported");
var keys = wallet.KeyManager;
const uint tip = 800001;
var expectedHeight = direct ? new Height.ChainHeight(tip - Constants.ResyncHeightMargin) : FilterCheckpoints.GetWasabiGenesisFilter(network).Header.Height;
if (keys.GetNetwork() != network || keys.GetBestHeight() != expectedHeight ||
	keys.DefaultReceiveScriptType != ScriptPubKeyType.TaprootBIP86 || keys.AutoCoinJoin ||
	keys.IsWatchOnly != (network == Network.RegTest) || keys.IsHardwareWallet != (network == Network.RegTest) ||
	!wallet.TryLogin("export-test", out _))
{
	throw new InvalidDataException("Unexpected wallet settings or login failure.");
}

var received = seeded || direct ? "Alice, Local" : "Alice";
string[] expected = direct ? [received, "Bob", "Carol"] : [received, "", ""];
if (direct)
{
	// Verify the stored rows before Wasabi can derive any labels from the keys.
	var stored = store.GetTransactions().ToArray();
	if (!stored.Select(tx => tx.GetHash()).SequenceEqual(raw.Take(3).Select(tx => tx.GetHash())) ||
		!stored.Select(tx => tx.Labels.ToString()).SequenceEqual(expected) ||
		stored[0].Height != new Height.ChainHeight(800000) || stored[1].Height != new Height.ChainHeight(800001) ||
		stored[2].Height != Height.Mempool || store.MempoolStore.GetTransactions().Single().GetHash() != raw[2].GetHash())
	{
		throw new InvalidDataException("Unexpected transferred transaction store.");
	}

	wallet.TransactionProcessor.Process(store.ConfirmedStore.GetTransactions());
	wallet.TransactionProcessor.Process(store.MempoolStore.GetTransactions());
}
else
{
	// Simulate a scan using only raw transactions. No Ginger label is supplied to Wasabi here.
	wallet.TransactionProcessor.Process(new SmartTransaction(raw[0], new Height.ChainHeight(800000), new uint256(1UL)));
	wallet.TransactionProcessor.Process(new SmartTransaction(raw[1], new Height.ChainHeight(800001), new uint256(2UL)));
	wallet.TransactionProcessor.Process(new SmartTransaction(raw[2], Height.Mempool));
	wallet.TransactionProcessor.Process(new SmartTransaction(raw[3], Height.Mempool));
	if (seeded)
	{
		// Record the simulated scan tip using the release's filter store and height serializer.
		var folder = Directory.CreateDirectory(Path.Combine(profile, "BitcoinStore", network.Name, "IndexStore"));
		using var index = BlockFilterSqliteStorage.FromFile(Path.Combine(folder.FullName, "IndexStore.sqlite"));
		var genesis = FilterCheckpoints.GetWasabiGenesisFilter(network);
		if (!index.TryAppend(FilterModel.Create(tip, new uint256(2UL), genesis.FilterData, uint256.One, 1700000000)))
		{
			throw new InvalidDataException("Cannot save the fixture filter.");
		}

		keys.SetBestHeight(tip);
	}
}

var history = await wallet.BuildHistorySummaryAsync();
if (!history.Select(row => row.Labels.ToString()).SequenceEqual(expected) ||
	!history.Select(row => row.GetHash()).SequenceEqual(raw.Take(3).Select(tx => tx.GetHash())))
{
	throw new InvalidDataException("Unexpected wallet history.");
}

var receive = history[0].WalletOutputs.Single().HdPubKey;
var change = history[1].WalletOutputs.Single().HdPubKey;
if (receive.IsInternal || receive.Labels.ToString() != "Alice" || !change.IsInternal ||
	change.Labels.ToString() != "Alice, Bob" || change.FullKeyPath.GetScriptTypeFromKeyPath() != ScriptPubKeyType.TaprootBIP86)
{
	throw new InvalidDataException("Unexpected receive or change key.");
}

if (!keys.IsWatchOnly)
{
	var master = keys.GetMasterExtKey("export-test");
	if (wallet.GetAllCoins().Any(coin => master.Derive(coin.HdPubKey.FullKeyPath).PrivateKey.PubKey != coin.HdPubKey.PubKey))
	{
		throw new InvalidDataException("The imported master key cannot reproduce the wallet's receive and change keys.");
	}
}

Console.WriteLine(direct
	? $"Wasabi {network} transaction merge passed. The stored history retained Alice, Local, Bob and Carol."
	: $"Wasabi {network} import passed. Received '{received}', both sends unlabeled, change 'Alice, Bob'.");
