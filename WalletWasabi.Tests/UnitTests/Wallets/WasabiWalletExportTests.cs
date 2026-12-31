using Microsoft.Data.Sqlite;
using NBitcoin;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using WalletWasabi.Blockchain.Analysis.Clustering;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.Daemon;
using WalletWasabi.Models;
using WalletWasabi.Stores;
using WalletWasabi.Tests.TestCommon;
using WalletWasabi.Wallets;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.Wallets;

public class WasabiWalletExportTests
{
	[Fact]
	public void CommandSelectsOneOrAllWalletsAndContinuesAfterAnError()
	{
		var root = TestDirectory.Get();
		var directory = new WalletDirectories(Network.Main, root);
		var output = Path.Combine(root, "export");
		foreach (var name in new[] { "First", "Másik tárca.1" })
		{
			KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), directory.GetWalletFilePaths(name).walletFilePath);
		}

		int? Run(params string[] args) => WasabiWalletExportCommand.TryRun([$"--datadir={root}", "--network=Main", "--exportwasabi", .. args]);
		Assert.Equal(1, Run("Missing"));
		Assert.Equal(1, Run("First", "Extra"));
		Assert.False(Directory.Exists(output));
		Assert.Equal(0, Run("Másik tárca.1"));
		Assert.True(File.Exists(Path.Combine(output, "Másik tárca.1.json")));
		Assert.True(File.Exists(Path.Combine(output, "Másik tárca.1.log")));
		Assert.False(File.Exists(Path.Combine(output, "First.json")));

		File.WriteAllText(Path.Combine(directory.WalletsDir, "Invalid.json"), "private wallet data");
		Assert.Equal(1, Run());
		Assert.True(File.Exists(Path.Combine(output, "First.json")));
		Assert.True(File.Exists(Path.Combine(output, "Másik tárca.1 (2).json")));
		Assert.False(File.Exists(Path.Combine(output, "Invalid.json")));
		var error = File.ReadAllText(Path.Combine(output, "Invalid.log"));
		Assert.DoesNotContain("private wallet data", error);
		Assert.DoesNotContain("2FA", error);
	}

	[Fact]
	public void CopyRequiresOneNameConfirmationAndASyncedImport()
	{
		var root = TestDirectory.Get();
		var target = Path.Combine(root, "Wasabi");
		var directory = new WalletDirectories(Network.Main, root);
		var file = directory.GetWalletFilePaths("My Wallet").walletFilePath;
		KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), directory.GetWalletFilePaths("Renamed").walletFilePath);
		int? Run(string answer, params string[] names) => WasabiWalletExportCommand.TryRun(
			[$"--datadir={root}", $"--wasabidatadir={target}", "--network=Main", "--copytowasabi", .. names], new StringReader(answer));

		Assert.Equal(1, Run("yes"));
		Assert.Equal(1, Run("yes", "My Wallet", "Renamed"));
		Assert.Equal(1, Run("yes", "Unknown"));
		Assert.Equal(1, Run("", "My Wallet"));
		Assert.Equal(1, Run("no", "My Wallet"));
		Assert.Equal(1, Run("yes please", "My Wallet"));
		Assert.False(Directory.Exists(target));
		Assert.False(Directory.Exists(Path.Combine(root, "export")));
		Directory.CreateDirectory(target);
		using (new FileStream(Path.Combine(target, ".wasabi-lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
		{
			Assert.Equal(1, Run("y", "My Wallet"));
			Assert.False(Directory.Exists(Path.Combine(target, "Wallets")));
		}

		Assert.Equal(1, Run("yes", "My Wallet"));
		Assert.False(Directory.Exists(Path.Combine(target, "Wallets")));
		var result = PrepareWasabiWallet(root, target, file);
		var synced = File.ReadAllText(result);
		// A wallet with the right file name but different account keys must not match.
		Assert.Equal(1, Run("yes", "Renamed"));
		var json = JsonNode.Parse(synced)!;
		json["BlockchainState"]!["Height"] = "481723";
		File.WriteAllText(result, json.ToJsonString());
		Assert.Equal(1, Run("yes", "My Wallet"));
		File.WriteAllText(result, synced);
		Assert.Equal(0, Run("YES", "My Wallet"));
		Assert.Equal(0, Run("yes", "My Wallet"));
		Assert.Equal(synced, File.ReadAllText(result));
		Assert.Single(Directory.GetFiles(Path.Combine(target, "Wallets")));
	}

	[Fact]
	public void CopyMergesOnlyLabelsEvenWhenConfirmationStatusDiffers()
	{
		var root = TestDirectory.Get();
		var target = Path.Combine(root, "Wasabi");
		var file = Path.Combine(root, "Wallets", "Test.json");
		var wallet = KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		var script = wallet.GetNextReceiveKey(LabelsArray.Empty).P2wpkhScript;
		var first = Receipt(script, 1, "New, old");
		var second = Receipt(script, 2, "Other");
		var confirmed = Path.Combine("ConfirmedTransactions", "2");
		using (var pending = OpenStore(root, "Mempool"))
		using (var chain = OpenStore(root, confirmed))
		{
			pending.BulkInsert(first, Receipt(script, 3, "Missing pending"));
			chain.BulkInsert(new SmartTransaction(second.Transaction, 800_001, uint256.One, labels: second.Labels),
				new SmartTransaction(Receipt(script, 4, "").Transaction, 800_002, new uint256(2)));
		}

		var existing = new SmartTransaction(first.Transaction, 700_000, new uint256(42), 8, "Old",
			isReplacement: true, isSpeedup: true, isCancellation: true, firstSeen: DateTimeOffset.UnixEpoch);
		using (var pending = OpenStore(target, "Mempool"))
		using (var chain = OpenStore(target, confirmed))
		{
			chain.BulkInsert(existing);
			pending.BulkInsert(new SmartTransaction(second.Transaction, Height.Mempool, labels: "Local"));
		}

		var imported = PrepareWasabiWallet(root, target, file);
		var original = File.ReadAllBytes(imported);
		new WasabiWalletExport(root, Network.Main).Export(file, target);
		Assert.Equal(original, File.ReadAllBytes(imported));
		using var saved = OpenStore(target, confirmed);
		using var mempool = OpenStore(target, "Mempool");
		Assert.True(saved.TryGet(first.GetHash(), out var merged));
		Assert.Equal("New, Old", merged.Labels.ToString());
		Assert.Equal(existing.Height, merged.Height);
		Assert.Equal(existing.BlockHash, merged.BlockHash);
		Assert.Equal(existing.BlockIndex, merged.BlockIndex);
		Assert.Equal(existing.FirstSeen, merged.FirstSeen);
		Assert.True(merged.IsReplacement && merged.IsSpeedup && merged.IsCancellation);
		Assert.True(mempool.TryGet(second.GetHash(), out var other));
		Assert.Equal("Local, Other", other.Labels.ToString());
		Assert.Equal(Height.Mempool, other.Height);
		Assert.False(saved.Contains(second.GetHash()));
		Assert.False(mempool.Contains(first.GetHash()));
		Assert.True(saved.Contains(Receipt(script, 4, "").GetHash()));
		Assert.True(mempool.Contains(Receipt(script, 3, "").GetHash()));
	}

	[Fact]
	public void CopyRejectsConflictingSpends()
	{
		var root = TestDirectory.Get();
		using var key = new Key();
		var target = new WasabiTransactionHistory(root, Network.Main);
		var incoming = Receipt(key.PubKey.WitHash.ScriptPubKey, 1, "Incoming");
		var existing = Receipt(key.PubKey.WitHash.ScriptPubKey, 2, "Existing");
		using (var pending = OpenStore(root, "Mempool"))
		{
			pending.BulkInsert(existing);
		}

		using var other = new Key();
		var conflict = Receipt(other.PubKey.WitHash.ScriptPubKey, 2, "Conflict");
		Assert.Throws<InvalidDataException>(() => target.Merge([incoming, conflict]));
		using var saved = OpenStore(root, "Mempool");
		Assert.Single(saved.GetAllTxids());
		Assert.True(saved.TryGet(existing.GetHash(), out var unchanged));
		Assert.Equal("Existing", unchanged.Labels.ToString());
	}

	[Fact]
	public void FailedMempoolInsertRollsBackConfirmedChangesAndPreservesWallet()
	{
		var root = TestDirectory.Get();
		var target = Path.Combine(root, "Wasabi");
		var file = Path.Combine(root, "Wallets", "Test.json");
		var wallet = KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		var script = wallet.GetNextReceiveKey(LabelsArray.Empty).P2wpkhScript;
		var confirmed = Path.Combine("ConfirmedTransactions", "2");
		using (var pending = OpenStore(root, "Mempool"))
		using (var chain = OpenStore(root, confirmed))
		{
			chain.BulkInsert(new SmartTransaction(Receipt(script, 1, "").Transaction, 800_001, uint256.One));
			pending.BulkInsert(Receipt(script, 2, "Pending"));
		}

		OpenStore(target, "Mempool").Dispose();
		var path = Path.Combine(target, "BitcoinStore", "Main", "Mempool", "Transactions.sqlite");
		using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString);
		connection.Open();
		using var command = connection.CreateCommand();
		command.CommandText = """CREATE TRIGGER fail BEFORE INSERT ON "transaction" BEGIN SELECT RAISE(ABORT, 'test'); END""";
		command.ExecuteNonQuery();

		var imported = PrepareWasabiWallet(root, target, file);
		var original = File.ReadAllBytes(imported);
		Assert.Throws<SqliteException>(() => new WasabiWalletExport(root, Network.Main).Export(file, target));
		Assert.Equal(original, File.ReadAllBytes(imported));
		Assert.False(File.Exists(Path.Combine(target, ".wasabi-lock")));
		using var saved = OpenStore(target, confirmed);
		Assert.True(saved.IsEmpty());
	}

	[Fact]
	public void TwoFactorAuthenticationProducesOnlyLogsUntilDisabled()
	{
		var root = TestDirectory.Get();
		var directory = new WalletDirectories(Network.Main, root);
		var output = Path.Combine(root, "export");
		var file = directory.GetWalletFilePaths("Protected").walletFilePath;
		var wallet = KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		wallet.EncryptionKey = "test-only";
		wallet.ToFile();
		var original = File.ReadAllText(file);
		// Ginger may still be waiting for the first authenticated startup to encrypt a wallet.
		KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), directory.GetWalletFilePaths("Pending").walletFilePath);
		var marker = Path.Combine(directory.WalletsDir, "2fa_info.gws");
		File.WriteAllText(marker, """{"ClientServerId":"test"}""");

		string[] command = [$"--datadir={root}", "--network=Main", "--exportwasabi"];
		Assert.Equal(1, WasabiWalletExportCommand.TryRun(command));
		Assert.Equal(2, Directory.GetFiles(output).Length);
		foreach (var name in new[] { "Protected", "Pending" })
		{
			var log = JsonNode.Parse(File.ReadAllText(Path.Combine(output, name + ".log")))!;
			Assert.Equal(name, log["Wallet"]!.ToString());
			var error = log["Error"]!.ToString();
			Assert.Contains("No Wasabi wallet JSON", error);
			Assert.Contains("2FA", error);
			Assert.Contains("turn off two-factor authentication", error);
			Assert.Contains("run the export again", error);
		}

		Assert.Equal(original, File.ReadAllText(file));
		Assert.True(File.Exists(marker));
		wallet.EncryptionKey = null;
		wallet.ToFile();
		File.Delete(marker);
		Assert.Equal(0, WasabiWalletExportCommand.TryRun([.. command, "Protected"]));
		var exported = Path.Combine(output, "Protected (2).json");
		Assert.True(File.Exists(exported));
		Assert.Empty(MissingLabels(exported));
	}

	[Fact]
	public void ExportsWasabiFieldsAndRestoresLabelsFromAttributes()
	{
		var root = TestDirectory.Get();
		var file = Path.Combine(root, "Wallets", "Test.json");
		var wallet = KeyManager.CreateNew(out _, "test", Network.Main, file);
		var receive = wallet.GetNextReceiveKey(new LabelsArray("Árvíz"));
		wallet.AutoCoinJoin = true;
		wallet.DefaultReceiveScriptType = ScriptPubKeyType.TaprootBIP86;
		wallet.SetBestHeight(850_000);

		// Leave the label only in the .attr file.
		var source = JsonNode.Parse(File.ReadAllText(file))!;
		source["HdPubKeys"]!.AsArray().Single(k => k!["Label"]!.ToString() == "Árvíz")!["Label"] = "";
		File.WriteAllText(file, source.ToJsonString());
		var exporter = new WasabiWalletExport(root, Network.Main);
		var destination = exporter.Export(file);
		Assert.Equal(Path.Combine(root, "export", "Test.json"), destination);
		Assert.Empty(MissingLabels(destination));
		Assert.Equal(source.ToJsonString(), File.ReadAllText(file));
		Assert.False(Directory.Exists(Path.Combine(root, "BitcoinStore")));

		var json = JsonNode.Parse(File.ReadAllText(destination))!;
		Assert.Null(json["GingerTransactionLabels"]);
		Assert.Null(json["GingerTransactions"]);
		foreach (string name in new[] { "EncryptedSecret", "ChainCode", "MasterFingerprint", "ExtPubKey", "TaprootExtPubKey", "AccountKeyPath", "TaprootAccountKeyPath" })
		{
			Assert.True(JsonNode.DeepEquals(source[name], json[name]));
		}

		Assert.Equal("0", json["BlockchainState"]!["Height"]!.ToString());
		Assert.Equal("Taproot", json["DefaultReceiveScriptType"]!.ToString());
		Assert.False(json["AutoCoinJoin"]!.GetValue<bool>());
		Assert.Null(json["BuySellWalletData"]);
		var key = json["HdPubKeys"]!.AsArray().Single(k => k!["FullKeyPath"]!.ToString() == receive.FullKeyPath.ToString());
		Assert.Equal("Árvíz", key!["Label"]!.ToString());
		var second = exporter.Export(file);
		Assert.Equal(Path.Combine(root, "export", "Test (2).json"), second);
		Assert.Empty(MissingLabels(second));
		Assert.Equal(4, Directory.GetFiles(Path.Combine(root, "export")).Length);
	}

	[Fact]
	public void SelectsExactOutpointsAcrossStoresWithoutChangingSource()
	{
		var testDirectory = TestDirectory.Get();
		var root = Path.Combine(testDirectory, "Ginger #1");
		var file = Path.Combine(root, "Wallets", "Test.json");
		var wallet = KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		var receive = wallet.GetNextReceiveKey(LabelsArray.Empty, ScriptPubKeyType.TaprootBIP86);
		using var other = new Key();
		var funding = Network.Main.CreateTransaction();
		funding.Inputs.Add(new TxIn(new OutPoint(uint256.One, 0)));
		funding.Outputs.Add(Money.Satoshis(5000), receive.P2Taproot);
		funding.Outputs.Add(Money.Satoshis(5000), other.PubKey.WitHash);

		SmartTransaction Spend(uint index, string label)
		{
			var tx = Network.Main.CreateTransaction();
			tx.Inputs.Add(new TxIn(new OutPoint(funding.GetHash(), index)));
			tx.Outputs.Add(Money.Satoshis(4000), other.PubKey.WitHash);
			return new SmartTransaction(tx, Height.Mempool, labels: new LabelsArray(label));
		}

		string confirmed = Path.Combine("ConfirmedTransactions", "2");
		using (var store = OpenStore(root, confirmed))
		{
			store.BulkInsert(new SmartTransaction(funding, 800_000, uint256.One));
		}

		var sweep = Spend(0, "Recipient");
		using (var store = OpenStore(root, "Mempool"))
		{
			var pending = new SmartTransaction(funding, Height.Mempool, labels: new LabelsArray("Pending receipt"));
			store.BulkInsert(sweep, Spend(1, "Another wallet"), pending);
		}

		var originals = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
		var destination = new WasabiWalletExport(root, Network.Main).Export(file);
		foreach (var (path, bytes) in originals)
		{
			Assert.Equal(bytes, File.ReadAllBytes(path));
		}

		Assert.Equal(2, Directory.GetFiles(Path.Combine(root, "BitcoinStore"), "*", SearchOption.AllDirectories).Length);
		var exported = KeyManager.FromFile(destination);
		Assert.True(exported.IsWatchOnly);
		Assert.True(exported.TryGetKeyForScriptPubKey(receive.P2Taproot, out var saved));
		Assert.Equal("Pending receipt", saved.Labels.ToString());
		var item = Assert.Single(MissingLabels(destination))!;
		Assert.Equal(sweep.GetHash().ToString(), item["TransactionId"]!.ToString());
		Assert.Null(item["BlockHeight"]);
		Assert.Equal("Recipient", Assert.Single(item["Labels"]!.AsArray())!.ToString());
	}

	[Fact]
	public void ReusedAddressKeepsOriginalLabelAndPerTransactionLabelsStaySeparate()
	{
		var root = TestDirectory.Get();
		var file = Path.Combine(root, "Wallets", "Test.json");
		var wallet = KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		var key = wallet.GetNextReceiveKey("Original");
		var first = Receipt(key.P2wpkhScript, 1, "First");
		var second = Receipt(key.P2wpkhScript, 2, "Second");
		using (var store = OpenStore(root, "Mempool"))
		{
			store.BulkInsert(first, second);
		}

		var export = new WasabiWalletExport(root, Network.Main).Export(file);
		Assert.True(KeyManager.FromFile(export).TryGetKeyForScriptPubKey(key.P2wpkhScript, out var saved));
		Assert.Equal("Original", saved.Labels.ToString());
		var entries = MissingLabels(export).ToDictionary(item => item!["TransactionId"]!.ToString(), item => item!["Labels"]![0]!.ToString());
		Assert.Equal("First", entries[first.GetHash().ToString()]);
		Assert.Equal("Second", entries[second.GetHash().ToString()]);
	}

	[Fact]
	public void SharedLabelsReachReusedAddressesWithoutSpreadingIndividualLabels()
	{
		var root = TestDirectory.Get();
		var file = Path.Combine(root, "Wallets", "Test.json");
		var wallet = KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		var shared = wallet.GetNextReceiveKey("Original");
		var partlyLabeled = wallet.GetNextReceiveKey("Another");
		using (var store = OpenStore(root, "Mempool"))
		{
			store.BulkInsert(
				Receipt(shared.P2wpkhScript, 1, "Shared, First, original"),
				Receipt(shared.P2wpkhScript, 2, "shared, Second, Original"),
				Receipt(partlyLabeled.P2wpkhScript, 3, "Private"),
				Receipt(partlyLabeled.P2wpkhScript, 4, ""));
		}

		var export = new WasabiWalletExport(root, Network.Main).Export(file);
		var missing = MissingLabels(export).SelectMany(item => item!["Labels"]!.AsArray()).Select(label => label!.ToString());
		Assert.Equal(["First", "Private", "Second"], missing.Order());
		var exported = KeyManager.FromFile(export);
		Assert.True(exported.TryGetKeyForScriptPubKey(shared.P2wpkhScript, out var first));
		Assert.Equal("Original, Shared", first.Labels.ToString());
		Assert.True(exported.TryGetKeyForScriptPubKey(partlyLabeled.P2wpkhScript, out var second));
		Assert.Equal("Another", second.Labels.ToString());
	}

	[Fact]
	public void RecoversCompleteLabelsWhenAllReceiptsToAnAddressAgree()
	{
		var root = TestDirectory.Get();
		var file = Path.Combine(root, "Wallets", "Test.json");
		var wallet = KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		var key = wallet.GetNextReceiveKey("Árvíz");
		var single = wallet.GetNextReceiveKey("Personal");
		using (var store = OpenStore(root, "Mempool"))
		{
			store.BulkInsert(
				Receipt(key.P2wpkhScript, 1, "Árvíz, Shop"),
				Receipt(key.P2wpkhScript, 2, "Árvíz, Shop"),
				Receipt(single.P2wpkhScript, 3, "Personal, Payer"));
		}

		var export = new WasabiWalletExport(root, Network.Main).Export(file);
		Assert.Empty(MissingLabels(export));
		var exported = KeyManager.FromFile(export);
		Assert.True(exported.TryGetKeyForScriptPubKey(key.P2wpkhScript, out var reused));
		Assert.Equal(new LabelsArray("Árvíz", "Shop"), reused.Labels);
		Assert.True(exported.TryGetKeyForScriptPubKey(single.P2wpkhScript, out var one));
		Assert.Equal(new LabelsArray("Personal", "Payer"), one.Labels);
	}

	[Fact]
	public void AvoidsAmbiguousAssignmentsWhenThereAreMultipleReceivingKeys()
	{
		var root = TestDirectory.Get();
		var file = Path.Combine(root, "Wallets", "Test.json");
		var wallet = KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		var key1 = wallet.GetNextReceiveKey("One");
		var key2 = wallet.GetNextReceiveKey("Two");
		var tx = Network.Main.CreateTransaction();
		tx.Inputs.Add(new TxIn(new OutPoint(uint256.One, 0)));
		tx.Outputs.Add(Money.Satoshis(5000), key1.P2wpkhScript);
		tx.Outputs.Add(Money.Satoshis(2000), key2.P2wpkhScript);
		using (var store = OpenStore(root, "Mempool"))
		{
			store.BulkInsert(new SmartTransaction(tx, Height.Mempool, labels: new LabelsArray("One", "Two", "Other")));
		}

		var export = new WasabiWalletExport(root, Network.Main).Export(file);
		Assert.Single(MissingLabels(export));
		var exported = KeyManager.FromFile(export);
		Assert.True(exported.TryGetKeyForScriptPubKey(key1.P2wpkhScript, out var first));
		Assert.Equal("One", first.Labels.ToString());
		Assert.True(exported.TryGetKeyForScriptPubKey(key2.P2wpkhScript, out var second));
		Assert.Equal("Two", second.Labels.ToString());
	}

	[Fact]
	public void ChangeCanRetainAPaymentLabelWithoutMakingItVisibleInHistory()
	{
		var root = TestDirectory.Get();
		var file = Path.Combine(root, "Wallets", "Test.json");
		var wallet = KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		var receive = wallet.GetNextReceiveKey("Alice");
		var change = wallet.GetKeys(KeyState.Clean, isInternal: true).First();
		change.SetLabel("Alice");
		wallet.SetKeyState(KeyState.Used, change);
		wallet.ToFile();
		var funding = Receipt(receive.P2wpkhScript, 1, "Alice");
		using var other = new Key();
		var payment = Network.Main.CreateTransaction();
		payment.Inputs.Add(new TxIn(new OutPoint(funding.GetHash(), 0)));
		payment.Outputs.Add(Money.Satoshis(1000), other.PubKey.WitHash);
		payment.Outputs.Add(Money.Satoshis(3000), change.GetAssumedScriptPubKey());
		using (var store = OpenStore(root, "Mempool"))
		{
			store.BulkInsert(funding, new SmartTransaction(payment, Height.Mempool, labels: new LabelsArray("Bob")));
		}

		var export = new WasabiWalletExport(root, Network.Main).Export(file);
		Assert.Single(MissingLabels(export));
		var exported = KeyManager.FromFile(export);
		Assert.True(exported.TryGetKeyForScriptPubKey(receive.P2wpkhScript, out var original));
		Assert.Equal("Alice", original.Labels.ToString());
		Assert.True(exported.TryGetKeyForScriptPubKey(change.GetAssumedScriptPubKey(), out var saved));
		Assert.True(saved.IsInternal);
		Assert.Equal(change.FullKeyPath, saved.FullKeyPath);
		Assert.Equal("Alice, Bob", saved.Labels.ToString());
		Assert.Equal("Bob", MissingLabels(export)[0]!["Labels"]![0]!.ToString());
	}

	private static SmartTransaction Receipt(Script script, uint index, string label)
	{
		var tx = Network.Main.CreateTransaction();
		tx.Inputs.Add(new TxIn(new OutPoint(uint256.One, index)));
		tx.Outputs.Add(Money.Satoshis(5000), script);
		return new SmartTransaction(tx, Height.Mempool, labels: new LabelsArray(label));
	}

	[Fact]
	public void RejectsKeysFromAnotherWalletsAttributes()
	{
		var root = TestDirectory.Get();
		var file = Path.Combine(root, "Wallets", "Test.json");
		KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		var other = KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter());
		other.GetNextReceiveKey(new LabelsArray("Other wallet"));
		File.WriteAllText(Path.ChangeExtension(file, ".attr"), JsonSerializer.Serialize(other.Attributes, KeyManager.JsonOptions));
		Assert.Throws<InvalidDataException>(() => new WasabiWalletExport(root, Network.Main).Export(file));
	}

	[Fact]
	public void RejectsHotRegTestWalletThatWasabiCannotUnlock()
	{
		var root = TestDirectory.Get();
		var file = Path.Combine(root, "Wallets", "RegTest", "Test.json");
		KeyManager.CreateNew(out _, "test", Network.RegTest, file);
		Assert.Throws<InvalidDataException>(() => new WasabiWalletExport(root, Network.RegTest).Export(file));
		Assert.False(File.Exists(Path.Combine(root, "export", "Test.json")));
		Assert.Contains("RegTest", File.ReadAllText(Path.Combine(root, "export", "Test.log")));
	}

	[Fact]
	public void RefusesIncompleteHistoryOrCorruptAttributesWithoutPublishingPartialExport()
	{
		var root = TestDirectory.Get();
		var file = Path.Combine(root, "Wallets", "Test.json");
		KeyManager.CreateNewWatchOnly(new ExtKey().Neuter(), new ExtKey().Neuter(), file);
		var exporter = new WasabiWalletExport(root, Network.Main);
		var mempool = Directory.CreateDirectory(Path.Combine(root, "BitcoinStore", "Main", "Mempool"));
		var database = Path.Combine(mempool.FullName, "Transactions.sqlite");
		File.WriteAllText(database, "invalid database");
		File.WriteAllText(database + "-wal", "pending");
		Assert.Throws<InvalidDataException>(() => exporter.Export(file));
		File.Delete(database + "-wal");
		Assert.Throws<SqliteException>(() => exporter.Export(file));
		Assert.Equal("invalid database", File.ReadAllText(database));
		File.WriteAllText(Path.ChangeExtension(file, ".attr"), "{");
		Assert.Throws<JsonException>(() => exporter.Export(file));
		Assert.Empty(Directory.GetFiles(Path.Combine(root, "export"), "*.json"));
	}

	private static string PrepareWasabiWallet(string root, string target, string file)
	{
		var export = new WasabiWalletExport(root, Network.Main).Export(file);
		var imported = Path.Combine(Directory.CreateDirectory(Path.Combine(target, "Wallets")).FullName, "Renamed.json");
		var json = JsonNode.Parse(File.ReadAllText(export))!;
		json["BlockchainState"]!["Height"] = "799901";
		File.WriteAllText(imported, json.ToJsonString());

		var directory = Directory.CreateDirectory(Path.Combine(target, "BitcoinStore", "Main", "IndexStore"));
		var index = Path.Combine(directory.FullName, "IndexStore.sqlite");
		using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = index, Pooling = false }.ConnectionString);
		connection.Open();
		using var command = connection.CreateCommand();
		command.CommandText = "CREATE TABLE filter (block_height INTEGER PRIMARY KEY); INSERT INTO filter VALUES(800002)";
		command.ExecuteNonQuery();
		return imported;
	}

	private static JsonArray MissingLabels(string export) =>
		JsonNode.Parse(File.ReadAllText(Path.ChangeExtension(export, ".log")))!["MissingLabels"]!.AsArray();

	private static TransactionSqliteStorage OpenStore(string root, string folder)
	{
		var directory = Directory.CreateDirectory(Path.Combine(root, "BitcoinStore", "Main", folder));
		return TransactionSqliteStorage.FromFile(new SqliteConnectionStringBuilder
		{
			DataSource = Path.Combine(directory.FullName, "Transactions.sqlite"),
			Pooling = false
		}, Network.Main);
	}
}
