using System;
using System.IO;
using System.Linq;
using WalletWasabi.Bases;
using WalletWasabi.Helpers;
using WalletWasabi.Wallets;

namespace WalletWasabi.Daemon;

public static class WasabiWalletExportCommand
{
	// Both entry points must handle export before startup migrates files or starts services.
	public static int? TryRun(string[] args, TextReader? input = null)
	{
		bool copy = args.Contains("--copytowasabi");
		if (!copy && !args.Contains("--exportwasabi"))
		{
			return null;
		}

		var command = args.Where(arg => !arg.StartsWith("--datadir=", StringComparison.OrdinalIgnoreCase)
			&& !arg.StartsWith("--network=", StringComparison.OrdinalIgnoreCase)
			&& !(copy && arg.StartsWith("--wasabidatadir=", StringComparison.OrdinalIgnoreCase))).ToArray();
		if (command is not (["--exportwasabi"] or ["--exportwasabi" or "--copytowasabi", _]) ||
			(command.Length == 2 && (string.IsNullOrWhiteSpace(command[1]) || command[1].StartsWith("--", StringComparison.Ordinal))))
		{
			Console.Error.WriteLine(copy ? "Usage: --copytowasabi <wallet name>" : "Usage: --exportwasabi [wallet name]");
			return 1;
		}

		try
		{
			var dataDir = ArgumentHelpers.TryGetValue("datadir", args, out var path) ? path : Config.DataDir;
			var configPath = Path.Combine(dataDir, "Config.json");
			var config = File.Exists(configPath) ? ConfigManagerNg.LoadFile<PersistentConfig>(configPath) : new PersistentConfig();
			var network = new Config(config, args).Network;
			var wallets = new WalletDirectories(network, dataDir).EnumerateWalletFiles()
				.Where(file => command.Length == 1 || Path.GetFileNameWithoutExtension(file.Name) == command[1])
				.ToArray();
			if (wallets.Length == 0)
			{
				Console.Error.WriteLine("No matching Ginger wallet found.");
				return 1;
			}

			string? wasabiDir = null;
			if (copy)
			{
				wasabiDir = Path.GetFullPath(ArgumentHelpers.TryGetValue("wasabidatadir", args, out var target) ? target :
					Environment.GetEnvironmentVariable("WASABI_DATADIR") ?? EnvironmentHelpers.GetUncachedDataDir(Path.Combine("WalletWasabi", "Client"), false));
				if (wallets.Length != 1 || Path.GetRelativePath(dataDir, wasabiDir) == ".")
				{
					Console.Error.WriteLine("Choose exactly one wallet and a separate Wasabi data folder.");
					return 1;
				}

				Console.WriteLine($"EXPERIMENTAL. Use at your own risk. This updates the {network.Name} transaction databases in {wasabiDir} for {wallets[0].Name}.");
				Console.WriteLine("First import and fully sync this wallet in Wasabi under the same user profile. Quit both apps and back up the entire Wasabi data folder.");
				Console.Write("Do you understand the risk and confirm you have made a backup? [y/N] ");
				var answer = (input ?? Console.In).ReadLine()?.Trim();
				if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) && !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
				{
					return 1;
				}
			}

			var exporter = new WasabiWalletExport(dataDir, network);
			int result = 0;
			foreach (var wallet in wallets)
			{
				try
				{
					var output = exporter.Export(wallet.FullName, wasabiDir);
					Console.WriteLine(copy ? $"Updated transactions for {output}. Reopen this wallet in Wasabi." :
						$"Exported {output}. Check the accompanying .log for missing transaction labels.");
				}
				catch (Exception ex)
				{
					Console.Error.WriteLine(ex is InvalidDataException ? ex.Message :
						$"Could not export {wallet.Name} ({ex.GetType().Name}). Check the export directory.");
					result = 1;
				}
			}

			return result;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"Cannot read the Ginger configuration or wallet directory ({ex.GetType().Name}).");
			return 1;
		}
	}
}
