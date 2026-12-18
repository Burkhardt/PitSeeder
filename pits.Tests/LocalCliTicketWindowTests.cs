using JsonPit;
using OsLib;

namespace PitSeeder.Tests;

public sealed class LocalCliTicketWindowTests : IDisposable
{
	private readonly RaiPath root;
	private readonly TimeSpan originalDuration;

	public LocalCliTicketWindowTests()
	{
		originalDuration = MasterFlagFile.TicketDuration;
		root = Os.TempDir / "RAIkeep" / "pitseeder-tests" / $"local-cli-ticket-window-{Guid.NewGuid():N}";
		root.mkdir();
	}

	public void Dispose()
	{
		MasterFlagFile.TicketDuration = originalDuration;
		Cleanup();
	}

	private void Cleanup()
	{
		try
		{
			if (root.Exists())
				new RaiFile(root.Path).rmdir(depth: 10, deleteFiles: true);
		}
		catch
		{
		}
	}

	[Fact]
	public void FiniteReadOnlyCli_ReleasesOwnProcessWindow_AndNextRunSucceeds()
	{
		MasterFlagFile.TicketDuration = TimeSpan.FromMinutes(5);
		CreatePit("Person", "InitialPerson");

		var firstRun = RunPits("-n", "-r", root.FullPath, "Person", "--json");
		var secondRun = RunPits("-n", "-r", root.FullPath, "Person", "--json");

		Assert.Equal(0, firstRun.exitCode);
		Assert.Equal(0, secondRun.exitCode);
		Assert.Empty(PitsProcessFlags(root / "Person"));
	}

	[Fact]
	public void TwentySequentialFiniteCliQueries_LeaveNoProcessFlags()
	{
		MasterFlagFile.TicketDuration = TimeSpan.FromMinutes(5);
		CreatePit("Person", "InitialPerson");

		for (var index = 0; index < 20; index++)
		{
			var run = RunPits("-n", "-r", root.FullPath, "Person", "--json");
			Assert.Equal(0, run.exitCode);
		}

		Assert.Empty(PitsProcessFlags(root / "Person"));
	}

	[Theory]
	[InlineData("-w")]
	[InlineData("--window")]
	[InlineData("--retain-window")]
	public void RetainWindowOption_KeepsFiniteCliWindowActive(string option)
	{
		MasterFlagFile.TicketDuration = TimeSpan.FromMinutes(5);
		CreatePit("Person", "RetainedPerson");

		var export = RunPits("export", "Person", "-n", "-r", root.FullPath, "--json", option);
		Assert.Equal(0, export.exitCode);
		var directory = root / "Person";
		Assert.Empty(PitsProcessFlags(directory));
		Assert.False(new MasterFlagFile(directory, "Master").Exists());

		var run = RunPits("seed", "Person", "--source", WriteSeed("AddedPerson", "Seed"),
			"-n", "-r", root.FullPath, option);

		Assert.Equal(0, run.exitCode);
		var flag = Assert.Single(PitsProcessFlags(directory));
		Assert.True(ProcessFlagFile.IsProcessWindowActive(directory, flag.Name));
		Assert.StartsWith($"Returned|{flag.Name}|", new MasterFlagFile(directory, "Master").ReadAllText());
	}

	[Fact]
	public void CliException_ReleasesOwnedProcessWindow()
	{
		MasterFlagFile.TicketDuration = TimeSpan.FromMinutes(5);
		CreatePit("Activity", "InitialActivity");
		var invalidSource = new TextFile(root, "invalid-seed", "json5")
		{
			Lines = ["this is not valid json"],
			Changed = true
		};
		invalidSource.Save();

		var run = RunPits("-n", "-s", invalidSource.FullName, "-r", root.FullPath, "Activity");

		Assert.Equal(1, run.exitCode);
		Assert.Empty(PitsProcessFlags(root / "Activity"));
	}

	[Fact]
	public void CliSeedPublishesChangesWhileApiHoldsTheLocalTicket()
	{
		CreatePit("Activity", "Original");
		var directory = root / "Activity";
		using var api = new Pit(directory, subscriber: "AfricaStage.Api", readOnly: false);
#pragma warning disable RAI018 // Hold the test writer between claim and save so a second OS process encounters a real held ticket.
		Assert.True(api.TryAcquireMaster().Acquired);
#pragma warning restore RAI018
		var held = api.MasterFlag().ReadAllText();
		Assert.StartsWith($"Held|{api.ExactProcessIdentity}|", held);
		var canonical = new TextFile(api.JsonFile.FullName);
		var before = canonical.ReadAllText();

		var run = RunPits("seed", "Activity", "--source", WriteSeed("CliActivity", "Seed"), "-r", root.FullPath, "-n");

		Assert.Equal(0, run.exitCode);
		Assert.Equal(held, api.MasterFlag().ReadAllText());
		Assert.Equal(before, canonical.ReadAllText());
		Assert.Contains(directory.EnumerateFiles("*.json"), file =>
			ChangeFile.IdentityOf(file.Name)?.StartsWith($"{Environment.MachineName}-pits-", StringComparison.Ordinal) == true
			&& new TextFile(file.FullName).ReadAllText().Contains("CliActivity", StringComparison.Ordinal));
	}

	[Fact]
	public void PitsCliAndApiOnSameMachine_WriteCanonicalOrChangeFilesAccordingToTicketOwner()
	{
		MasterFlagFile.TicketDuration = TimeSpan.FromMinutes(5);
		var activityPath = root / "Activity";
		// v3.13.2 (CR003): master ownership records the exact process identity.
		var apiExactIdentity = ProcessFlagFile.CurrentFlagName("AfricaStage.Api");
		var cliParticipantPrefix = $"{Environment.MachineName}-pits-";

		var apiPit = new Pit(activityPath, readOnly: false, autoload: false, subscriber: "AfricaStage.Api");
		try
		{
			var initialItem = new PitItem("ApiInitialActivity");
			initialItem.SetProperty(new { Source = "AfricaStage.Api", Phase = "Startup" });
			apiPit.Add(initialItem);
			Assert.Equal(PitSaveOutcome.Wrote, apiPit.SaveWithOutcome(force: true).Outcome);
			var master = apiPit.MasterFlag();
			var returned = master.ReadAllText();
			Assert.StartsWith($"Returned|{apiExactIdentity}|", returned);

			// During its own cooldown the API publishes changes and leaves the returned ticket intact.
			var shutdownItem = new PitItem("ApiShutdownFlushActivity");
			shutdownItem.SetProperty(new { Source = "AfricaStage.Api", Phase = "Shutdown" });
			apiPit.Add(shutdownItem);
			Assert.Equal(PitSaveOutcome.PublishedAsChanges, apiPit.SaveWithOutcome().Outcome);
			Assert.Equal(returned, master.ReadAllText());
			Assert.Contains(apiPit.PitDir.EnumerateFiles("*.json"),
				file => ChangeFile.IdentityOf(file.Name) == apiExactIdentity);
			var canonicalFile = new TextFile(apiPit.JsonFile.FullName);
			Assert.DoesNotContain("ApiShutdownFlushActivity", canonicalFile.ReadAllText());

			// A separate process can immediately claim the returned local ticket and merge the change.
			var seed = WriteSeed("CliSeededActivity", "Seed");
			var run = RunPits("-n", "-s", seed, "-r", root.FullPath, "Activity");
			Assert.Equal(0, run.exitCode);
			Assert.StartsWith($"Returned|{cliParticipantPrefix}", master.ReadAllText());
			var canonical = canonicalFile.ReadAllText();
			Assert.Contains("ApiInitialActivity", canonical);
			Assert.Contains("CliSeededActivity", canonical);
			Assert.Contains("ApiShutdownFlushActivity", canonical);
		}
		finally
		{
			apiPit.Dispose();
		}
	}

	private string WriteSeed(string id, string phase)
	{
		var source = new TextFile(root, id, "json5")
		{
			Lines = [$$"""
		[
		  {
		    "Id": "{{id}}",
		    "Source": "pits",
		    "Phase": "{{phase}}"
		  }
		]
		"""],
			Changed = true
		};
		source.Save();
		return source.FullName;
	}

	private void CreatePit(string name, string itemId)
	{
		// Dispose releases the process-wide canonical-path ownership (CR003 §4).
		using var pit = new Pit(root / name, readOnly: false, autoload: false, unflagged: true);
		var item = new PitItem(itemId);
		item.SetProperty(new { Source = "test" });
		pit.Add(item);
		pit.Save(force: true);
	}

	private static List<RaiFile> PitsProcessFlags(RaiPath pitPath) =>
		pitPath.EnumerateFiles($"{Environment.MachineName}-pits-*.flag")
			.ToList();

	private static (int exitCode, string output) RunPits(params string[] args)
	{
		var pitsDll = new RaiFile(new RaiPath(AppContext.BaseDirectory), "pits", "dll");
		Assert.True(pitsDll.Exists(), $"Expected pits.dll at {pitsDll.FullName}");

		var result = PitsCommand.ForManagedAssembly(pitsDll).Run(args);
		return (result.ExitCode, result.Output);
	}
}
