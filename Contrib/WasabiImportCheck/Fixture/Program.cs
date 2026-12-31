using NBitcoin;
using WalletWasabi.Blockchain.Analysis.Clustering;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.Models;
using WalletWasabi.Wallets;

// Offline synthetic data. Never fund this test wallet.
if (args is not ([_] or [_, "RegTest"]) || Path.Exists(args[0]))
{
	throw new ArgumentException("Expected a new fixture directory and optionally RegTest.");
}

const string password = "export-test";
var root = args[0];
var network = args.Length == 1 ? Network.Main : Network.RegTest;
var walletFile = new WalletDirectories(network, root).GetWalletFilePaths("Test").walletFilePath;
var signer = KeyManager.CreateNew(out _, password, network);
var master = signer.GetMasterExtKey(password);
var keys = network == Network.Main
	? signer
	: KeyManager.CreateNewHardwareWalletWatchOnly(signer.MasterFingerprint!.Value, signer.SegwitExtPubKey, signer.TaprootExtPubKey, network);
keys.SetFilePath(walletFile);
// Alice exists only in the transaction store, so the exporter must recover this label.
var receive = keys.GetNextReceiveKey(LabelsArray.Empty);
var change = keys.GetKeys(KeyState.Clean, isInternal: true).First(k => k.FullKeyPath.GetScriptTypeFromKeyPath() == ScriptPubKeyType.TaprootBIP86);
// Exercise both a missing payment label and the usual inherited change labels.
change.SetLabel(network == Network.Main ? new LabelsArray("Alice") : new LabelsArray("Alice", "Bob"));
keys.SetKeyState(KeyState.Used, receive);
keys.SetKeyState(KeyState.Used, change);
keys.DefaultReceiveScriptType = ScriptPubKeyType.TaprootBIP86;
keys.AutoCoinJoin = true;
keys.SetBestHeight(800001);

using var bob = new Key();
using var carol = new Key();
var funding = network.CreateTransaction();
funding.Inputs.Add(new TxIn(new OutPoint(new uint256(1234UL), 0)));
funding.Outputs.Add(Money.Satoshis(800000), receive.P2wpkhScript);
var payment = network.CreateTransactionBuilder()
	.AddCoins(new Coin(funding, 0)).AddKeys(master.Derive(receive.FullKeyPath).PrivateKey)
	.Send(bob.PubKey.WitHash, Money.Satoshis(100000)).SetChange(change.P2Taproot)
	.SendFees(Money.Satoshis(1000)).BuildTransaction(true);

Transaction Spend(Script previousOutput, Key key) =>
	network.CreateTransactionBuilder()
		.AddCoins(payment.Outputs.AsCoins().Single(coin => coin.ScriptPubKey == previousOutput)).AddKeys(key)
		.SendAllRemaining(carol.PubKey.WitHash.ScriptPubKey).SendFees(Money.Satoshis(1000)).BuildTransaction(true);

var sweep = Spend(change.P2Taproot, master.Derive(change.FullKeyPath).PrivateKey);
// Same parent transaction as the sweep, but this input belongs to Bob.
var unrelated = Spend(bob.PubKey.WitHash.ScriptPubKey, bob);
File.WriteAllLines(Path.Combine(root, "raw.txt"), [funding.ToHex(), payment.ToHex(), sweep.ToHex(), unrelated.ToHex()]);
await using var store = new AllTransactionStore(Path.Combine(root, "BitcoinStore", network.Name), network);
await store.InitializeAsync();
store.AddOrUpdate(new SmartTransaction(funding, 800000, new uint256(1UL), labels: new LabelsArray("Alice")));
store.AddOrUpdate(new SmartTransaction(payment, 800001, new uint256(2UL), labels: new LabelsArray("Bob")));
store.AddOrUpdate(new SmartTransaction(sweep, Height.Mempool, labels: new LabelsArray("Carol")));
store.AddOrUpdate(new SmartTransaction(unrelated, Height.Mempool, labels: new LabelsArray("Unrelated")));
