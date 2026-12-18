using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Varcom.Contracts;
using Varcom.Generators;
using Xunit;

namespace Varcom.Tests.Generators;

public sealed class CommandGeneratorTests
{
	private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
		.Split(Path.PathSeparator).Append(typeof(ICommand).Assembly.Location).Distinct()
		.Select(path => MetadataReference.CreateFromFile(path)).ToArray();

	[Theory]
	[InlineData("public class Player { [Cmd(\"move\")] public void Move(int x, int y, int X) { } }")]
	[InlineData("[Cmd(\"move\")] public readonly record struct Move(int x, int y, int X) : ICommand;")]
	[InlineData("[Cmd(\"move\")] public readonly record struct Move(int x, int y, int X) : ICommand;" +
	            "[CmdHandler(typeof(Move))] public class Player : ICommandHandler<Move> {" +
	            "public CommandResult Handle(in Move command) => CommandResult.Ok(); }")]
	public void ParameterNamesMustBeUniqueIgnoringCase(string declaration)
	{
		var compilation = CreateCompilation("using Varcom; using Varcom.Contracts; " + declaration);
		Assert.DoesNotContain(compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
		GeneratorDriver driver = CSharpGeneratorDriver.Create(new CommandGenerator().AsSourceGenerator());
		driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

		var error = Assert.Single(diagnostics);
		Assert.Equal("VARCOM001", error.Id);
		Assert.Equal(DiagnosticSeverity.Error, error.Severity);
		Assert.Same(compilation.SyntaxTrees.First(), error.Location.SourceTree);
		Assert.Equal("X", error.Location.SourceTree!.GetText().ToString(error.Location.SourceSpan));
		Assert.Contains("'x'", error.GetMessage());
		Assert.Contains("'X'", error.GetMessage());
		foreach (var tree in output.SyntaxTrees.Except(compilation.SyntaxTrees))
			Assert.DoesNotContain("\"move\"", tree.ToString());
	}

	[Theory]
	[MemberData(nameof(Declarations))]
	public void Generate_ValidatesDeclaration(string scenario, string source, bool invalid)
	{
		var compilation = CreateCompilation(source);
		GeneratorDriver driver = CSharpGeneratorDriver.Create(new CommandGenerator().AsSourceGenerator());
		driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
		if (invalid)
		{
			Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "VARCOM001" && diagnostic.Severity == DiagnosticSeverity.Error);
			return;
		}

		var errors = output.GetDiagnostics().Concat(diagnostics).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
			.ToArray();
		Assert.True(errors.Length == 0, $"{scenario}: {string.Join(Environment.NewLine, errors.Select(error => error.ToString()))}");
		using var stream = new MemoryStream();
		Assert.True(output.Emit(stream).Success, $"{scenario}: generated consumer must compile");
	}

	[Theory]
	[InlineData(true, true)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(false, false)]
	public void PartialCommandChecksImplementationRegardlessOfAttributeLocation(bool attributeOnDefinition, bool isAsync)
	{
		const string attribute = "[Varcom.Cmd(\"run\")]";
		var definition = $"public partial class Owner {{ {(attributeOnDefinition ? attribute : "")} public partial void Run(); }}";
		var body = isAsync
			? "public async partial void Run() { await System.Threading.Tasks.Task.Yield(); }"
			: "public partial void Run() { }";
		var implementation = CSharpSyntaxTree.ParseText(
			$"public partial class Owner {{ {(attributeOnDefinition ? "" : attribute)} {body} }}");
		var compilation = CreateCompilation(definition).AddSyntaxTrees(implementation);
		Assert.DoesNotContain(compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
		GeneratorDriver driver = CSharpGeneratorDriver.Create(new CommandGenerator().AsSourceGenerator());
		driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
		var registrations = output.SyntaxTrees
			.Single(tree => tree.FilePath.EndsWith("Varcom.Registrations.g.cs", StringComparison.Ordinal)).ToString();
		var metadata = output.SyntaxTrees
			.SingleOrDefault(tree => tree.FilePath.EndsWith("Varcom.Metadata.g.cs", StringComparison.Ordinal))?.ToString() ?? "";
		if (isAsync)
		{
			var error = Assert.Single(diagnostics);
			Assert.Equal("VARCOM001", error.Id);
			Assert.Equal(DiagnosticSeverity.Error, error.Severity);
			Assert.Same(implementation, error.Location.SourceTree);
			Assert.DoesNotContain("RegisterMethod(", registrations);
			Assert.DoesNotContain("\"run\"", metadata);
			return;
		}

		Assert.Empty(diagnostics);
		Assert.Contains("RegisterMethod(", registrations);
		Assert.Contains("\"run\"", metadata);
		using var stream = new MemoryStream();
		Assert.True(output.Emit(stream).Success);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ConditionalCommandsAreRejectedRegardlessOfBuildSymbols(bool defined)
	{
		const string source = """
		                      using System.Diagnostics;
		                      using Varcom;
		                      public class Base
		                      {
		                          [Conditional("TRACE_CMD")] public virtual void Inherited() { }
		                      }
		                      public partial class Owner : Base
		                      {
		                          [Cmd("direct"), Conditional("TRACE_CMD")] public void Direct() { }
		                          [Cmd("inherited")] public override void Inherited() { }
		                          [Cmd("first")] public partial void First();
		                          [Conditional("TRACE_CMD")] public partial void First() { }
		                          [Conditional("TRACE_CMD")] public partial void Second();
		                          [Cmd("second")] public partial void Second() { }
		                      }
		                      """;
		var options = CommandOptions(defined);
		var compilation = CreateCompilation(source, options);
		Assert.DoesNotContain(compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
		GeneratorDriver driver = CSharpGeneratorDriver.Create([new CommandGenerator().AsSourceGenerator()], parseOptions: options);
		driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

		Assert.Equal(4, diagnostics.Length);
		Assert.All(diagnostics, error =>
		{
			Assert.Equal("VARCOM001", error.Id);
			Assert.Equal(DiagnosticSeverity.Error, error.Severity);
			Assert.Contains("Conditional", error.GetMessage());
		});
		Assert.Equal(new[] { "Direct", "First", "Inherited", "Second" },
			diagnostics.Select(d => d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan)).Order(StringComparer.Ordinal));
		Assert.All(output.SyntaxTrees.Except(compilation.SyntaxTrees), tree =>
		{
			Assert.DoesNotContain("RegisterMethod(", tree.ToString());
			Assert.DoesNotContain("AddMetadata(", tree.ToString());
		});
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void PreprocessorGuardControlsRegistrationAndMetadata(bool defined)
	{
		const string source = """
		                      public class Owner
		                      {
		                          [Varcom.Cmd("always")] public void Always() { }
		                      #if TRACE_CMD
		                          [Varcom.Cmd("trace")] public void Trace() { }
		                      #endif
		                      }
		                      """;
		var options = CommandOptions(defined);
		var compilation = CreateCompilation(source, options);
		GeneratorDriver driver = CSharpGeneratorDriver.Create([new CommandGenerator().AsSourceGenerator()], parseOptions: options);
		driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
		Assert.Empty(diagnostics);
		Assert.DoesNotContain(output.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
		foreach (var file in new[] { "Varcom.Registrations.g.cs", "Varcom.Metadata.g.cs" })
		{
			var code = output.SyntaxTrees.Single(tree => tree.FilePath.EndsWith(file, StringComparison.Ordinal)).ToString();
			Assert.Contains("\"always\"", code);
			Assert.Equal(defined, code.Contains("\"trace\"", StringComparison.Ordinal));
		}
	}

	private static CSharpParseOptions CommandOptions(bool defined) =>
		defined ? CSharpParseOptions.Default.WithPreprocessorSymbols("TRACE_CMD") : CSharpParseOptions.Default;

	[Theory]
	[MemberData(nameof(InvalidCommandUses))]
	public void Compile_RejectsNonStructCommands(string scenario, string source)
	{
		var diagnostics = CreateCompilation(source).GetDiagnostics();
		Assert.True(diagnostics.Any(diagnostic => diagnostic.Id == "CS0453" && diagnostic.Severity == DiagnosticSeverity.Error),
			$"{scenario}: expected a struct constraint error");
	}

	[Theory]
	[InlineData(NullableContextOptions.Disable)]
	[InlineData(NullableContextOptions.Enable)]
	public void GeneratedFilesOwnTheirNullableContext(NullableContextOptions context)
	{
		var source = """
		             using Varcom;
		             using Varcom.Contracts;
		             [Cmd("add")] public readonly record struct AddCommand(int Count) : ICommand;
		             [CmdHandler(typeof(AddCommand))]
		             public sealed class AddHandler : ICommandHandler<AddCommand>
		             {
		                 public CommandResult Handle(in AddCommand command) => CommandResult.Ok();
		             }
		             public sealed class Settings
		             {
		                 [Var("number")] public int Number { get; set; }
		                 [Cmd("ping")] public void Ping() { }
		             }
		             [CmdModule] public sealed partial class ConsumerCommands { }
		             """;
		if (context == NullableContextOptions.Disable)
			source += "public static class ConsumerState { public static string Value() => null; }";
		var compilation = CSharpCompilation.Create("NullableConsumer",
			new[] { CSharpSyntaxTree.ParseText(source) }, References,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: context));
		GeneratorDriver driver = CSharpGeneratorDriver.Create(new CommandGenerator().AsSourceGenerator());
		driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
		Assert.DoesNotContain(output.GetDiagnostics().Concat(diagnostics),
			d => d.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error);
		Assert.Equal(context, ((CSharpCompilation)output).Options.NullableContextOptions);
		var generated = output.SyntaxTrees.Except(compilation.SyntaxTrees).ToArray();
		Assert.NotEmpty(generated);
		Assert.All(generated, tree => Assert.Contains("#nullable enable", tree.ToString()));
	}

	private static CSharpCompilation CreateCompilation(string source, CSharpParseOptions? options = null) => CSharpCompilation.Create(
		"Consumer",
		new[]
		{
			CSharpSyntaxTree.ParseText(source, options),
			CSharpSyntaxTree.ParseText("[Varcom.CmdModule] public partial class TestCommands { }", options)
		}, References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

	public static TheoryData<string, string, bool> Declarations()
	{
		var cases = new (string Name, string Source, bool Invalid)[]
		{
			("Mixed owner: command method, writable and readonly variables", """
			                                                                 using Varcom;
			                                                                 using Varcom.Contracts;
			                                                                 public sealed class Settings
			                                                                 {
			                                                                     [Var("gravity")] public float Gravity { get; set; } = 800;
			                                                                     [Var("profile")] public CmdString Profile => "default";
			                                                                     [Cmd("reset")] public CommandResult Reset() { Gravity = 800; return CommandResult.Ok(); }
			                                                                     [Cmd("noop")] public void Noop() { }
			                                                                 }
			                                                                 """, false),
			("Command structs and enum defaults", """
			                                      using Varcom;
			                                      using Varcom.Contracts;
			                                      public enum Mode { One, Two }
			                                      [Cmd("set")] public readonly record struct SetCmd(Mode Mode = Mode.One, double Value = 2.5) : ICommand;
			                                      [CmdHandler(typeof(SetCmd))] public sealed class SetHandler : ICommandHandler<SetCmd>
			                                      { public CommandResult Handle(in SetCmd c) => CommandResult.Ok(); }
			                                      """, false),
			("Text views and optional empty text", """
			                                       using Varcom;
			                                       using Varcom.Contracts;
			                                       [Cmd("text")] public readonly record struct TextCmd(CmdString Text = default) : ICommand;
			                                       [CmdHandler(typeof(TextCmd))] public sealed class TextHandler : ICommandHandler<TextCmd>
			                                       { public CommandResult Handle(in TextCmd c) => CommandResult.Ok(c.Text); }
			                                       public class Owner { [Var("label")] public CmdString Label { get; set; } }
			                                       """, false),
			("Allocating string arguments are rejected", """
			                                             using Varcom;
			                                             using Varcom.Contracts;
			                                             public class Owner { [Cmd("bad")] public void Bad(string text) {} }
			                                             """, true),
			("Invalid parameter type", """
			                           using Varcom;
			                           using Varcom.Contracts;
			                           public class Owner { [Cmd("bad")] public void Bad(System.DateTime x) {} }
			                           """, true),
			("Private variable getter", """
			                            using Varcom;
			                            using Varcom.Contracts;
			                            public class Owner { [Var("bad")] private int Bad { get; set; } }
			                            """, true),
			("Mismatched handler", """
			                       using Varcom;
			                       using Varcom.Contracts;
			                       [Cmd("test")] public readonly record struct TestCmd(int X) : ICommand;
			                       [CmdHandler(typeof(TestCmd))] public class Handler { }
			                       """, true),
			("Async void command", """
			                       using Varcom;
			                       public class Owner { [Cmd("bad")] public async void Bad() { await System.Threading.Tasks.Task.Yield(); } }
			                       """, true),
			("Async command", """
			                  using Varcom;
			                  using Varcom.Contracts;
			                  public class Owner { [Cmd("bad")] public async System.Threading.Tasks.Task Bad() { await System.Threading.Tasks.Task.Yield(); } }
			                  """, true),
			("Unsupported owner", """
			                      using Varcom;
			                      using Varcom.Contracts;
			                      public class Owner<T> { [Var("bad")] public int Bad { get; set; } }
			                      """, true),
			("Struct variable owner is rejected to avoid editing a copy", """
			                                                              using Varcom;
			                                                              using Varcom.Contracts;
			                                                              public struct Owner { [Var("bad")] public int Bad { get; set; } }
			                                                              """, true),
			("Invalid name", """
			                 using Varcom;
			                 using Varcom.Contracts;
			                 public class Owner { [Cmd("123")] public void Bad() {} }
			                 """, true)
		};
		var data = new TheoryData<string, string, bool>();
		foreach (var test in cases)
			data.Add(test.Name, test.Source, test.Invalid);
		return data;
	}

	public static TheoryData<string, string> InvalidCommandUses()
	{
		var invalidCommandUses = new (string Name, string Source)[]
		{
			("Class commands cannot be enqueued", """
			                                      using Varcom;
			                                      using Varcom.Contracts;
			                                      public class Bad : ICommand { }
			                                      public static class Usage { public static void Run(CommandProcessor p) => p.Enqueue(new Bad()); }
			                                      """),
			("Interface-typed commands cannot be enqueued", """
			                                                using Varcom;
			                                                using Varcom.Contracts;
			                                                public static class Usage { public static void Run(CommandProcessor p, ICommand c) => p.Enqueue(c); }
			                                                """),
			("Class commands cannot have typed handlers or registrations", """
			                                                               using Varcom;
			                                                               using Varcom.Contracts;
			                                                               public class Bad : ICommand { }
			                                                               public abstract class Handler : ICommandHandler<Bad> { public abstract CommandResult Handle(in Bad command); }
			                                                               public static class Usage
			                                                               {
			                                                                   public static void Run(CommandRegistry r, Handler h) => r.Register<Bad>(
			                                                                       new CommandInfo("bad", "", System.Array.Empty<CommandParameter>()), _ => new Bad(), h);
			                                                               }
			                                                               """)
		};
		var data = new TheoryData<string, string>();
		foreach (var test in invalidCommandUses)
			data.Add(test.Name, test.Source);
		return data;
	}
}
