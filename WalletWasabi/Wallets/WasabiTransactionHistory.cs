using Microsoft.Data.Sqlite;
using NBitcoin;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using WalletWasabi.Blockchain.Analysis.Clustering;
using WalletWasabi.Blockchain.BlockFilters;
using WalletWasabi.Blockchain.Blocks;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.Helpers;
using WalletWasabi.Stores;

namespace WalletWasabi.Wallets;

// Ginger and Wasabi v2.8.5 use the same transaction store layout.
internal sealed class WasabiTransactionHistory(string directory, Network network)
{
	private readonly string _confirmed = Path.Combine(directory, "BitcoinStore", network.Name, "ConfirmedTransactions", Constants.ConfirmedTransactionsVersion, "Transactions.sqlite");
	private readonly string _mempool = Path.Combine(directory, "BitcoinStore", network.Name, "Mempool", "Transactions.sqlite");

	private Dictionary<uint256, SmartTransaction>? _transactions;

	internal record MissingLabels(string TransactionId, DateTimeOffset FirstSeenUtc, int? BlockHeight, string[] Labels);

	private Dictionary<uint256, SmartTransaction> ReadTransactions()
	{
		Dictionary<uint256, SmartTransaction> byId = [];
		foreach (var tx in ReadStore(_confirmed).Concat(ReadStore(_mempool)))
		{
			// A confirmation can leave the same tx in both stores.
			if (!byId.TryAdd(tx.GetHash(), tx))
			{
				byId[tx.GetHash()].TryUpdate(tx);
			}
		}

		return byId;
	}

	public (SmartTransaction[] Transactions, int Labeled, List<MissingLabels> Missing) ApplyLabels(HdPubKey[] keys)
	{
		// All wallets on this network share the same transaction stores.
		var byId = _transactions ??= ReadTransactions();
		var scripts = keys.ToDictionary(key => key.GetAssumedScriptPubKey());
		// Check the exact parent output to include sends without change, in any mempool order.
		bool SpendsOwnOutput(TxIn input) =>
			byId.TryGetValue(input.PrevOut.Hash, out var parent) &&
			input.PrevOut.N < parent.Transaction.Outputs.Count &&
			scripts.ContainsKey(parent.Transaction.Outputs[(int)input.PrevOut.N].ScriptPubKey);

		var history = new List<(SmartTransaction Tx, HdPubKey[] ReceivingKeys)>();
		Dictionary<HdPubKey, LabelsArray> common = [];
		foreach (var tx in byId.Values)
		{
			var outputs = tx.Transaction.Outputs.Select(o => scripts.GetValueOrDefault(o.ScriptPubKey)).OfType<HdPubKey>().Distinct().ToArray();
			if (outputs.Length == 0 && !tx.Transaction.Inputs.Any(SpendsOwnOutput))
			{
				continue;
			}

			var receiving = outputs.Where(key => !key.IsInternal).ToArray();
			history.Add((tx, receiving));

			// A reused address contributes the same labels to every payment. Only add
			// labels common to all its receipts, including receipts with no labels.
			// Never guess which of several receiving addresses a label describes.
			foreach (var key in receiving)
			{
				Include(key, receiving.Length == 1 ? tx.Labels : LabelsArray.Empty);
			}

			// Ginger also stores payment labels on ordinary change. A change key
			// retains them as address metadata, but cannot supply a history label.
			foreach (var key in outputs.Where(key => key.IsInternal))
			{
				bool simpleChange = outputs.Length == 1 && tx.Transaction.Inputs.All(SpendsOwnOutput);
				Include(key, simpleChange ? tx.Labels : LabelsArray.Empty);
			}
		}

		foreach (var (key, extra) in common)
		{
			key.SetLabel(LabelsArray.Merge(key.Labels, extra));
		}

		List<MissingLabels> missing = [];
		int labeled = 0;
		foreach (var (tx, receiving) in history.Where(entry => !entry.Tx.Labels.IsEmpty))
		{
			labeled++;
			// Match Wasabi's TransactionProcessor on a fresh rescan. Inputs and
			// internal outputs never contribute to TransactionSummary.Labels.
			var visible = receiving.SelectMany(key => key.Labels);
			var extra = tx.Labels.Except(visible, StringComparer.OrdinalIgnoreCase).ToArray();
			if (extra.Length > 0)
			{
				missing.Add(new(tx.GetHash().ToString(), tx.FirstSeen.ToUniversalTime(), tx.Confirmed ? tx.Height.Value : null, extra));
			}
		}

		return (history.Select(entry => entry.Tx).ToArray(), labeled, missing);

		void Include(HdPubKey key, LabelsArray extra)
		{
			common[key] = common.TryGetValue(key, out var previous)
				? new LabelsArray(previous.Intersect(extra, StringComparer.OrdinalIgnoreCase))
				: extra;
		}
	}

	// Wasabi v2.8.5 saves the last processed height minus 101. This can detect an
	// unfinished local scan, but only the running Wasabi client knows the network tip.
	public static void CheckSync(string directory, Network network, string? height)
	{
		var index = Path.Combine(directory, "BitcoinStore", network.Name, "IndexStore", "IndexStore.sqlite");
		const string message = "Open the imported wallet in Wasabi, let it finish syncing, then quit Wasabi and retry.";
		if (!File.Exists(index) || !int.TryParse(height, out var savedHeight))
		{
			throw new InvalidDataException(message);
		}

		using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
		{
			DataSource = index, Mode = SqliteOpenMode.ReadOnly, Pooling = false
		}.ConnectionString);
		connection.Open();
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT MAX(block_height) FROM filter";
		var firstHeight = SmartHeader.GetStartingHeader(network, IndexType.SegwitTaproot).Height;
		if (command.ExecuteScalar() is not long tip || tip <= firstHeight || savedHeight != Math.Max(0, tip - 101))
		{
			throw new InvalidDataException(message);
		}
	}

	public void Merge(SmartTransaction[] transactions)
	{
		if (transactions.Length == 0)
		{
			return;
		}

		TransactionSqliteStorage Open(string path)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			return TransactionSqliteStorage.FromFile(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }, network);
		}

		// Initialize both schemas before attaching the mempool to the confirmed store.
		using var confirmed = Open(_confirmed);
		using var mempool = Open(_mempool);

		// Never decide between competing spends on behalf of Wasabi.
		var existing = confirmed.GetAllTxids().Concat(mempool.GetAllTxids()).ToHashSet();
		var spends = transactions.Where(tx => !existing.Contains(tx.GetHash()) && !tx.Transaction.IsCoinBase)
			.SelectMany(tx => tx.Transaction.Inputs).Select(input => input.PrevOut).ToHashSet();
		if (spends.Count > 0 && confirmed.GetAll(CancellationToken.None).Concat(mempool.GetAll(CancellationToken.None))
			.Any(tx => tx.Transaction.Inputs.Any(input => spends.Contains(input.PrevOut))))
		{
			throw new InvalidDataException("A different transaction in Wasabi spends the same output. Sync both wallets and retry.");
		}

		confirmed.MergeWalletTransactions(_mempool, transactions);
	}

	private IEnumerable<SmartTransaction> ReadStore(string path)
	{
		if (File.Exists(Path.ChangeExtension(path, ".dat")))
		{
			throw new InvalidDataException("Migrate the legacy transaction store before exporting.");
		}

		if (!File.Exists(path))
		{
			yield break;
		}

		// Immutable reads prevent SQLite from creating sidecars. Do not ignore pending writes.
		using var file = File.OpenRead(path);
		if (new FileInfo(path + "-wal") is { Exists: true, Length: > 0 } || File.Exists(path + "-journal"))
		{
			throw new InvalidDataException("Close the wallet application cleanly before exporting.");
		}

		using var store = TransactionSqliteStorage.FromFile(new SqliteConnectionStringBuilder
		{
			DataSource = new Uri(path).AbsoluteUri + "?immutable=1",
			Mode = SqliteOpenMode.ReadOnly,
			Pooling = false
		}, network);
		foreach (var tx in store.GetAll(CancellationToken.None))
		{
			yield return tx;
		}
	}
}
