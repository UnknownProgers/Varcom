using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Varcom.Contracts;
using Varcom.Generators;
using Xunit;

namespace Varcom.Tests.Generators;

public sealed class CommandModuleGeneratorTests
{
	private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
		.Split(Path.PathSeparator).Append(typeof(ICommand).Assembly.Location).Distinct()
		.Select(path => MetadataReference.CreateFromFile(path)).ToArray();

	private const string Owners = """
	                              using System;
	                              using Varcom;
	                              public sealed class First : IDisposable
	                              {
	                                  public int Calls { get; private set; }
	                                  public bool IsDisposed { get; private set; }
	                                  public void Dispose() => IsDisposed = true;
	                                  [Cmd("first")] public void Execute() => Calls++;
	                              }
	                              public sealed class Second
	                              {
	                                  [Var("second")] public int Number { get; set; }
	                              }
	                              """;

	[Theory]
	[InlineData("public class A { [Cmd(\"run\")] public void Run() {} [Var(\"RUN\")] public int Count; }")]
	[InlineData("public class A { [Var(\"run\")] public int Count; } public class B { [Var(\"Run\")] public int Value { get; set; } }")]
	[InlineData("public class A { [Cmd(\"run\")] public void Run() {} [Cmd(\"run\")] public void Run(int x) {} }")]
	[InlineData("[Cmd(\"run\")] public readonly record struct Run() : ICommand;" +
	            "[CmdHandler(typeof(Run))] public class A : ICommandHandler<Run> {" +
	            "public CommandResult Handle(in Run command) => CommandResult.Ok();" +
	            "[Var(\"Run\")] public int Count; }")]
	public void AutomaticModuleReportsBothConflictingDeclarations(string owners)
	{
		var (_, diagnostics) = Generate(Create("using Varcom; using Varcom.Contracts; " + owners +
		                                      " [CmdModule] public partial class GameCommands { }"));
		var error = Assert.Single(diagnostics);
		Assert.Equal("VARCOM001", error.Id);
		Assert.Contains("GameCommands", error.GetMessage());
		Assert.True(error.Location.IsInSource);
		Assert.True(Assert.Single(error.AdditionalLocations).IsInSource);
	}

	[Fact]
	public void ExplicitModuleChecksOnlyItsSelectedOwners()
	{
		const string source = """
			using Varcom;
			public class A { [Cmd("run")] public void Run() {} }
			public class B { [Var("RUN")] public int Value; }
			[CmdModule(typeof(A))] public partial class First { }
			[CmdModule(typeof(B))] public partial class Second { }
			""";
		var separate = Generate(Create(source));
		AssertNoErrors(separate.Compilation, separate.Diagnostics);
		var combined = Generate(Create(source + "[CmdModule(typeof(A), typeof(B))] public partial class Both {}"));
		Assert.Contains("Both", Assert.Single(combined.Diagnostics).GetMessage());
	}

	[Fact]
	public void OwnersWithoutModuleRequireAnExplicitDeclaration()
	{
		var (output, diagnostics) = Generate(Create(Owners));
		Assert.Contains(diagnostics, d => d.Id == "VARCOM001" && d.GetMessage().Contains("[CmdModule]"));
		Assert.Null(output.GetTypeByMetadataName("Varcom.Generated.Assembly_ModuleConsumer.CommandBindings"));
	}

	[Fact]
	public void AssemblyWithoutOwnersDoesNotRequireAModule()
	{
		var (output, diagnostics) = Generate(Create("public class PlainService { }"));
		AssertNoErrors(output, diagnostics);
	}

	[Fact]
	public void ExplicitModulesKeepTheirRegistrationsIndependent()
	{
		var assembly = Load(Owners + """
		                             [CmdModule(typeof(First))] public sealed partial class FirstModule { }
		                             [CmdModule(typeof(Second))] public sealed partial class SecondModule { }
		                             """);
		Assert.DoesNotContain(assembly.GetTypes(), type => type.Name == "CommandBindings");
		var registry = new CommandRegistry();
		var first = Activator.CreateInstance(assembly.GetType("First")!)!;
		var second = Activator.CreateInstance(assembly.GetType("Second")!)!;
		var firstModule = (IDisposable)Activator.CreateInstance(assembly.GetType("FirstModule")!, registry, first)!;
		var processor = new CommandProcessor(registry);
		Assert.True(processor.Enqueue("first").IsSuccess);
		Assert.True(processor.Enqueue("second 7").IsSuccess);
		CommandResult unavailable = default;
		processor.Update(r => unavailable = r);
		Assert.Equal(CommandErrorCode.UnknownCommand, unavailable.Error.Code);
		using var secondModule = (IDisposable)Activator.CreateInstance(assembly.GetType("SecondModule")!, registry, second)!;
		Assert.True(processor.Enqueue("second 7").IsSuccess);
		processor.Update();
		Assert.Equal(1, first.GetType().GetProperty("Calls")!.GetValue(first));
		Assert.Equal(7, second.GetType().GetProperty("Number")!.GetValue(second));

		firstModule.Dispose();
		firstModule.Dispose();
		Assert.True(processor.Enqueue("first").IsSuccess);
		Assert.True(processor.Enqueue("second 8").IsSuccess);
		processor.Update();
		Assert.Equal(8, second.GetType().GetProperty("Number")!.GetValue(second));
		Assert.Equal(false, first.GetType().GetProperty("IsDisposed")!.GetValue(first));
	}

	[Fact]
	public void EmptySelectionDiscoversLocalOwnersAndUsesTypedConstructor()
	{
		var assembly = Load(Owners + """
		                             namespace Game { [CmdModule] internal partial class AllCommands { } }
		                             """);
		var module = assembly.GetType("Game.AllCommands")!;
		var parameters = module.GetConstructors().Single().GetParameters();
		Assert.Equal(new[] { typeof(CommandRegistry), assembly.GetType("First"), assembly.GetType("Second") },
			parameters.Select(p => p.ParameterType).ToArray());
	}

	[Fact]
	public void ExplicitOwnerOrderAndDuplicateChecksAreLocalToEachModule()
	{
		var assembly = Load(Owners + """
		                             [CmdModule] public partial class All { }
		                             [CmdModule(typeof(Second), typeof(First))] public partial class Reverse { }
		                             [CmdModule(typeof(First))] public partial class Subset { }
		                             """);
		var parameters = assembly.GetType("Reverse")!.GetConstructors().Single().GetParameters();
		Assert.Equal(new[] { typeof(CommandRegistry), assembly.GetType("Second"), assembly.GetType("First") },
			parameters.Select(p => p.ParameterType).ToArray());

		var (_, diagnostics) = Generate(Create(Owners + """
		                                      [CmdModule(typeof(First), typeof(Second), typeof(First))]
		                                      public partial class Duplicate { }
		                                      """));
		Assert.Contains(diagnostics, d => d.Id == "VARCOM001" && d.GetMessage().Contains("'First' more than once"));
	}

	[Fact]
	public void ExplicitModuleRollsBackWhenALaterOwnerConflicts()
	{
		var assembly = Load(Owners + """
		                             [CmdModule(typeof(First), typeof(Second))] public partial class Pair { }
		                             """);
		var registry = new CommandRegistry();
		using var existing = registry.RegisterMethod(new("second", "", Array.Empty<CommandParameter>()), _ => CommandResult.Ok());
		var exception = Assert.Throws<TargetInvocationException>(() => Activator.CreateInstance(assembly.GetType("Pair")!,
			registry, Activator.CreateInstance(assembly.GetType("First")!), Activator.CreateInstance(assembly.GetType("Second")!)));
		Assert.IsType<ArgumentException>(exception.InnerException);
		Assert.Single(registry.GetEntries());
		Assert.Equal("second", registry.GetEntries()[0].Info.Name);
	}

	[Theory]
	[InlineData("using Varcom; [CmdModule] public partial class Empty { }")]
	[InlineData("using Varcom; namespace @namespace { [CmdModule] public partial class @event { } }")]
	public void EmptyAndEscapedModuleDeclarationsCompile(string source)
	{
		var (output, diagnostics) = Generate(Create(source));
		AssertNoErrors(output, diagnostics);
		using var stream = new MemoryStream();
		Assert.True(output.Emit(stream).Success);
	}

	[Theory]
	[InlineData("[CmdModule(typeof(First))] public class Broken { }")]
	[InlineData("[CmdModule(typeof(First))] public abstract partial class Broken { }")]
	[InlineData("[CmdModule(typeof(First))] public partial class Broken<T> { }")]
	[InlineData("[CmdModule(typeof(First))] public partial record Broken;")]
	[InlineData("public class Outer { [CmdModule] public partial class Broken { } }")]
	[InlineData("[CmdModule] file partial class Broken { }")]
	[InlineData("[CmdModule(typeof(First), typeof(First))] public partial class Broken { }")]
	[InlineData("[CmdModule(typeof(string))] public partial class Broken { }")]
	[InlineData("[CmdModule(null)] public partial class Broken { }")]
	[InlineData("[CmdModule(typeof(First), null)] public partial class Broken { }")]
	[InlineData("[CmdModule] public partial class Broken { public Broken() {} }")]
	[InlineData("[CmdModule] public partial class Broken { public void Dispose() {} }")]
	[InlineData("[CmdModule] public partial class Broken : IDisposable { void IDisposable.Dispose() {} }")]
	[InlineData("[CmdModule] public partial class Broken { private object _varcomRegistration; }")]
	[InlineData("[CmdModule] public partial class Broken { [Cmd(\"bad\")] public void Execute() {} }")]
	[InlineData("public class Empty { } [CmdModule(typeof(Empty))] public partial class Broken { }")]
	public void InvalidModulesProduceDiagnosticsWithoutGeneratorCrashes(string declaration)
	{
		var (_, diagnostics) = Generate(Create(Owners + declaration));
		Assert.Contains(diagnostics, d => d.Id == "VARCOM001" && d.Severity == DiagnosticSeverity.Error);
		Assert.DoesNotContain(diagnostics, d => d.Id == "AD0001");
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ReferencedOwnersRequireAvailableGeneratedRegistration(bool generateRegistration)
	{
		const string feature = "using Varcom; public class External { [Cmd(\"external\")] public void Execute() {} }";
		var compilation = Create(feature + " [CmdModule] public partial class FeatureCommands { }", "Feature");
		if (generateRegistration) compilation = Generate(compilation).Compilation;
		using var stream = new MemoryStream();
		Assert.True(compilation.Emit(stream).Success);
		var reference = MetadataReference.CreateFromImage(stream.ToArray());
		var source = "using Varcom; [CmdModule(typeof(External))] public partial class Imports { }";
		var (output, diagnostics) = Generate(Create(source).AddReferences(reference));
		if (!generateRegistration)
		{
			Assert.Contains(diagnostics, d => d.Id == "VARCOM001");
			return;
		}

		AssertNoErrors(output, diagnostics);
		using var emitted = new MemoryStream();
		Assert.True(output.Emit(emitted).Success);
	}

	[Fact]
	public void ImportedNameConflictPointsToTheLocalModule()
	{
		using var library = EmitGenerated(Create("""
			using Varcom;
			public class External { [Cmd("run")] public void Run() {} }
			[CmdModule] public partial class FeatureCommands { }
			""", "Feature"));
		var consumer = Create("""
			using Varcom;
			public class Local { [Var("RUN")] public int Value; }
			[CmdModule(typeof(Local), typeof(External))] public partial class Imports { }
			""").AddReferences(MetadataReference.CreateFromImage(library.ToArray()));
		var error = Assert.Single(Generate(consumer).Diagnostics);
		Assert.Equal("Imports", error.Location.SourceTree!.GetText().ToString(error.Location.SourceSpan));
		Assert.Contains("External.Run", error.GetMessage());
		Assert.Contains("Local.Value", error.GetMessage());
	}

	[Fact]
	public void ImportedModuleExecutesAndUnregistersCommandsFromAnotherAssembly()
	{
		const string feature = """
			using Varcom;
			using Varcom.Contracts;
			namespace Gameplay;

			[Cmd("move")] public readonly record struct Move(int Steps) : ICommand;

			[CmdHandler(typeof(Move))]
			public sealed class Player : ICommandHandler<Move>
			{
				[Var("speed")] public int Speed { get; set; } = 1;
				public int Position { get; private set; }

				public CommandResult Handle(in Move command)
				{
					Position += command.Steps * Speed;
					return CommandResult.Ok();
				}
			}

			[CmdModule] public partial class GameplayCommands { }
			""";
		const string consumer = """
			using Varcom;
			using Gameplay;

			[CmdModule(typeof(Player))] public partial class GameCommands { }

			public static class Game
			{
				public static int Run(CommandRegistry registry)
				{
					var player = new Player();
					using var module = new GameCommands(registry, player);
					var processor = new CommandProcessor(registry);
					processor.Enqueue("speed 12; move 3");
					processor.Enqueue(new Move(2));
					processor.Update();
					return player.Position;
				}
			}
			""";

		var suffix = Guid.NewGuid().ToString("N");
		var context = new AssemblyLoadContext("Game_" + suffix, isCollectible: true);
		try
		{
			using var library = EmitGenerated(Create(feature, "Gameplay_" + suffix));
			var reference = MetadataReference.CreateFromImage(library.ToArray());
			context.LoadFromStream(library);
			using var app = EmitGenerated(Create(consumer, "Game_" + suffix).AddReferences(reference));
			var game = context.LoadFromStream(app).GetType("Game", throwOnError: true)!;
			var run = game.GetMethod("Run")!.CreateDelegate<Func<CommandRegistry, int>>();
			var registry = new CommandRegistry();
			Assert.Equal(60, run(registry));
			Assert.Empty(registry.GetEntries());
			Assert.Equal(60, run(registry));
		}
		finally
		{
			context.Unload();
		}
	}

	private static CSharpCompilation Create(string source, string name = "ModuleConsumer") => CSharpCompilation.Create(name,
		new[] { CSharpSyntaxTree.ParseText(source) }, References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

	private static (CSharpCompilation Compilation, ImmutableArray<Diagnostic> Diagnostics) Generate(
		CSharpCompilation input)
	{
		GeneratorDriver driver = CSharpGeneratorDriver.Create(new CommandGenerator().AsSourceGenerator());
		driver.RunGeneratorsAndUpdateCompilation(input, out var output, out var diagnostics);
		return ((CSharpCompilation)output, diagnostics);
	}

	private static Assembly Load(string source)
	{
		using var stream = EmitGenerated(Create(source, "ModuleConsumer_" + Guid.NewGuid().ToString("N")));
		return Assembly.Load(stream.ToArray());
	}

	private static MemoryStream EmitGenerated(CSharpCompilation input)
	{
		var (output, diagnostics) = Generate(input);
		AssertNoErrors(output, diagnostics);
		var stream = new MemoryStream();
		var result = output.Emit(stream);
		Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
		stream.Position = 0;
		return stream;
	}

	private static void AssertNoErrors(CSharpCompilation output, ImmutableArray<Diagnostic> diagnostics)
	{
		var errors = output.GetDiagnostics().Concat(diagnostics).Where(d => d.Severity == DiagnosticSeverity.Error);
		Assert.True(!errors.Any(), string.Join(Environment.NewLine, errors));
	}
}
