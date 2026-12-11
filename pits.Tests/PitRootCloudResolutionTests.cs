using System.Reflection;
using OsLib;

namespace PitSeeder.Tests;

public class PitRootCloudResolutionTests
{
	[Theory]
	[InlineData("RAIkeep.Test.Cli", "RAIkeep.Test.Cli")]
	[InlineData("RAIkeep.Test.Cli/", "RAIkeep.Test.Cli")]
	[InlineData("/RAIkeep.Test.Cli", "RAIkeep.Test.Cli")]
	[InlineData("AIA", "AIA")]
	[InlineData("AfricaStage", "AfricaStage")]
	public void Help_WithExplicitCloud_ResolvesPitRootUnderConfiguredCloudRoot(string pitRootArgument, string tenant)
	{
		var provider = Os.TestDataCloud;
		if (provider is null || !Os.CloudRoot(provider).Exists())
			Assert.Skip("Requires an available TestDataCloud.");
		var expectedPitRoot = (Os.CloudRoot(provider) / tenant).FullPath;

		var (exitCode, output) = InvokePitsMain("-h", "-c", provider, "-r", pitRootArgument);

		Assert.Equal(0, exitCode);
		Assert.NotNull(Messages.PitRoot);
		Assert.Equal(expectedPitRoot, Messages.PitRoot.FullPath);
		Assert.Contains("-r, --pitroot", output);
		Assert.DoesNotContain($"{Icons.Info} PitRoot\t", output);
		Assert.Contains(expectedPitRoot, output);
	}

	private static (int exitCode, string output) InvokePitsMain(params string[] args)
	{
		ResetMessages();

		var programType = typeof(Messages).Assembly.GetType("Program", throwOnError: true)!;
		var main = programType.GetMethod("Main", BindingFlags.NonPublic | BindingFlags.Static)!;

		var originalOut = Console.Out;
		var originalError = Console.Error;
		using var output = new StringWriter();
		using var error = new StringWriter();

		try
		{
			Console.SetOut(output);
			Console.SetError(error);
			var exitCode = (int)main.Invoke(null, [args])!;
			return (exitCode, output.ToString() + error.ToString());
		}
		finally
		{
			Console.SetOut(originalOut);
			Console.SetError(originalError);
		}
	}

	private static void ResetMessages()
	{
		Messages.Debug = false;
		Messages.CloudProvider = null;
		Messages.PitRoot = null;
		Messages.PitName = null;
		Messages.Source = null;
		Messages.Export = null;
		Messages.Json = false;
		Messages.Wwwa = false;
		Messages.Banner = false;
	}
}
