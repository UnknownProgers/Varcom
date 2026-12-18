using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Varcom.Generators;

[Generator]
public sealed class CommandGenerator : IIncrementalGenerator
{
	internal static readonly DiagnosticDescriptor Invalid = new(
		"VARCOM001",
		"Unsupported Varcom declaration",
		"{0}",
		"Varcom",
		DiagnosticSeverity.Error,
		true);

	public void Initialize(IncrementalGeneratorInitializationContext context)
	{
		var commands = Attributed(context, "Varcom.CmdAttribute");
		var variables = Attributed(context, "Varcom.VarAttribute");
		var handlers = Attributed(context, "Varcom.CmdHandlerAttribute");
		var modules = Attributed(context, "Varcom.CmdModuleAttribute");
		var declarations = commands.Combine(variables).Combine(handlers).Select((data, _) =>
			data.Left.Left.Concat(data.Left.Right).Concat(data.Right).Distinct(SymbolEqualityComparer.Default).ToArray());
		var analysis = declarations.Select(static (symbols, _) => Analyze(symbols))
			.WithTrackingName("Varcom.Analysis");
		var assembly = context.CompilationProvider.Select(static (c, _) => Safe(c.AssemblyName ?? "Application"));
		var registrations = analysis.Select(static (a, _) => a.Registrations.ToImmutableArray())
			.WithComparer(FragmentComparer.Instance).Combine(assembly).WithTrackingName("Varcom.Registrations");
		context.RegisterSourceOutput(registrations, static (output, data) =>
			EmitRegistrations(output, data.Left, data.Right));

		var entries = analysis.Select(static (a, _) => a.Metadata.Entries)
			.WithComparer(FragmentComparer.Instance).Combine(assembly).WithTrackingName("Varcom.Metadata");
		var conflict = context.CompilationProvider.Select(static (c, _) =>
			c.GetTypeByMetadataName("Varcom.Generated." + Safe(c.AssemblyName ?? "Application") + ".CommandMetadata"));
		context.RegisterSourceOutput(entries.Combine(conflict), static (output, data) =>
			CommandMetadataGenerator.Emit(output, data.Left.Left, data.Left.Right, data.Right));

		// Module validation needs current symbols, including registrations from referenced assemblies.
		var moduleAnalysis = analysis.Combine(modules).Combine(context.CompilationProvider).Select(static (data, _) =>
			CommandModuleGenerator.Analyze(data.Right, data.Left.Right.OfType<INamedTypeSymbol>().ToArray(), data.Left.Left.Owners))
			.WithTrackingName("Varcom.ModuleAnalysis");
		var moduleModels = moduleAnalysis.SelectMany(static (a, _) => a.Modules.ToImmutableArray())
			.WithTrackingName("Varcom.Modules");
		context.RegisterSourceOutput(moduleModels, CommandModuleGenerator.Emit);

		context.RegisterSourceOutput(analysis.SelectMany(static (a, _) => a.Diagnostics.ToImmutableArray()),
			static (output, diagnostic) => output.ReportDiagnostic(diagnostic));
		context.RegisterSourceOutput(moduleAnalysis.SelectMany(static (a, _) => a.Diagnostics.ToImmutableArray()),
			static (output, diagnostic) => output.ReportDiagnostic(diagnostic));
	}

	private static IncrementalValueProvider<ImmutableArray<ISymbol>> Attributed(IncrementalGeneratorInitializationContext context,
		string name) =>
		context.SyntaxProvider.ForAttributeWithMetadataName(name, static (_, _) => true,
			static (c, _) => c.TargetSymbol).Collect();

	private sealed class FragmentComparer : IEqualityComparer<ImmutableArray<string>>
	{
		internal static readonly FragmentComparer Instance = new();

		public bool Equals(ImmutableArray<string> x, ImmutableArray<string> y) => x.SequenceEqual(y);
		public int GetHashCode(ImmutableArray<string> fragments) => fragments.Length;
	}

	private sealed class Analysis
	{
		internal readonly List<Diagnostic> Diagnostics = new();
		internal readonly List<INamedTypeSymbol> Owners = new();
		internal readonly List<string> Registrations = new();
		internal readonly CommandMetadataGenerator Metadata = new();
	}

	private static Analysis Analyze(ISymbol[] symbols)
	{
		var result = new Analysis();
		var diagnostics = result.Diagnostics;
		var metadata = result.Metadata;
		foreach (var command in symbols.OfType<INamedTypeSymbol>().Where(t => Attribute(t, "Cmd") != null)
			         .OrderBy(Type, StringComparer.Ordinal))
		{
			if (CommandParameters(diagnostics, command, out var parameters))
				metadata.Command(command, Info(Attribute(command, "Cmd")!, parameters, true));
		}

		var owners = symbols
			.Where(s => s is IMethodSymbol or IPropertySymbol or IFieldSymbol || Attribute(s, "CmdHandler") != null)
			.Select(s => s is INamedTypeSymbol t ? t : s.ContainingType)
			.Distinct(SymbolEqualityComparer.Default).OfType<INamedTypeSymbol>()
			.OrderBy(Type, StringComparer.Ordinal);
		foreach (var owner in owners)
		{
			if (owner.TypeKind != TypeKind.Class || owner.DeclaredAccessibility != Accessibility.Public || owner.ContainingType != null ||
			    owner.IsGenericType || owner.IsStatic)
			{
				Report(diagnostics, owner, "Varcom owners must be public, non-static, non-generic top-level classes.");
				continue;
			}

			var registrations = new List<string>();
			var valid = AddHandler(diagnostics, owner, registrations, metadata);
			// Metadata IDs are one-based positions, including unannotated and implicit members.
			var memberId = 0;
			foreach (var member in owner.GetMembers())
			{
				memberId++;
				if (member is IMethodSymbol method && Attribute(member, "Cmd") is { } cmd)
					valid &= AddMethod(diagnostics, method, cmd, registrations, metadata, memberId);
				if (Attribute(member, "Var") is { } variable)
					valid &= AddVariable(diagnostics, member, variable, registrations, metadata, memberId);
			}

			if (!valid || registrations.Count == 0)
				continue;

			result.Owners.Add(owner);
			var sb = new StringBuilder();
			sb.Append("    public static global::System.IDisposable Register(this global::Varcom.CommandRegistry registry, ")
				.Append(Type(owner)).AppendLine(" owner)\n    {");
			sb.AppendLine("        return global::Varcom.RegistrationGroup.Create(");
			sb.Append(string.Join(",\n", registrations.Select(r => "            () => " + r)));
			sb.AppendLine(");\n    }");
			result.Registrations.Add(sb.ToString());
		}

		return result;
	}

	private static void EmitRegistrations(SourceProductionContext output, ImmutableArray<string> registrations, string assembly)
	{
		var sb = new StringBuilder("// <auto-generated/>\n#nullable enable\n");
		sb.Append("namespace Varcom.Generated.").Append(assembly).AppendLine(";");
		sb.AppendLine("public static class CommandRegistration\n{");
		foreach (var registration in registrations) sb.Append(registration);
		sb.AppendLine("}");
		output.AddSource("Varcom.Registrations.g.cs", sb.ToString());
	}

	private static bool AddHandler(List<Diagnostic> diagnostics, INamedTypeSymbol owner, List<string> registrations,
		CommandMetadataGenerator metadata)
	{
		var attr = Attribute(owner, "CmdHandler");
		if (attr == null)
			return true;

		if (attr.ConstructorArguments.FirstOrDefault().Value is not INamedTypeSymbol command ||
		    Attribute(command, "Cmd") is not { } declaration)
		{
			Report(diagnostics, owner, "CmdHandler must reference a command struct marked with Cmd.");
			return false;
		}

		if (!owner.AllInterfaces.Any(i =>
			    i.OriginalDefinition.ToDisplayString() == "Varcom.Contracts.ICommandHandler<TCommand>" &&
			    SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], command)))
		{
			Report(diagnostics, owner, "Handler must implement ICommandHandler<T> for its declared command.");
			return false;
		}

		if (!CommandParameters(diagnostics, command, out var parameters)) return false;
		metadata.Command(command, Info(declaration, parameters, true));
		var info = Info(declaration, parameters, false);
		registrations.Add(
			$"registry.Register<{Type(command)}>({info}, args => new {Type(command)}({Arguments(parameters)}), owner)");
		return true;
	}

	private static bool CommandParameters(List<Diagnostic> diagnostics, INamedTypeSymbol command, out IParameterSymbol[] parameters)
	{
		parameters = Array.Empty<IParameterSymbol>();

		if (command.TypeKind != TypeKind.Struct || command.IsGenericType || command.ContainingType != null ||
		    command.DeclaredAccessibility != Accessibility.Public ||
		    !command.AllInterfaces.Any(i => i.ToDisplayString() == "Varcom.Contracts.ICommand"))
		{
			Report(diagnostics, command, "Commands must be public, non-generic top-level structs implementing ICommand.");
			return false;
		}

		var ctors = command.InstanceConstructors
			.Where(c => c.DeclaredAccessibility == Accessibility.Public && !c.IsImplicitlyDeclared)
			.ToArray();

		if (ctors.Length == 0)
			parameters = Array.Empty<IParameterSymbol>();
		else if (ctors.Length == 1)
			parameters = ctors[0].Parameters.ToArray();
		else
		{
			Report(diagnostics, command, "Command needs one unambiguous public constructor.");
			return false;
		}

		if (!Parameters(diagnostics, command, parameters) || !Name(diagnostics, command, Attribute(command, "Cmd")!))
			return false;
		return true;
	}

	private static bool AddMethod(List<Diagnostic> diagnostics, IMethodSymbol method, AttributeData attr, List<string> registrations,
		CommandMetadataGenerator metadata, int memberId)
	{
		var implementation = method.PartialImplementationPart ?? method;
		if (implementation.IsAsync)
		{
			Report(diagnostics, implementation, "Cmd methods must be synchronous. Async implementations are not supported.");
			return false;
		}

		if (method.IsConditional)
		{
			Report(diagnostics, method,
				"Cmd methods cannot be Conditional because the compiler can omit the call. Use #if around the command declaration.");
			return false;
		}

		if (method.DeclaredAccessibility != Accessibility.Public || method.IsGenericMethod ||
		    method.MethodKind != MethodKind.Ordinary || method.ReturnsByRef || method.ReturnsByRefReadonly ||
		    !method.ReturnsVoid && method.ReturnType.ToDisplayString() != "Varcom.Contracts.CommandResult")
		{
			Report(diagnostics, method, "Cmd methods must be public non-generic methods returning void or CommandResult.");
			return false;
		}

		var parameters = method.Parameters.ToArray();
		if (!Parameters(diagnostics, method, parameters) || !Name(diagnostics, method, attr))
			return false;
		var target = method.IsStatic ? Type(method.ContainingType) : "owner";
		var call = $"{target}.@{method.Name}({Arguments(parameters)})";
		var body = method.ReturnsVoid ? $"{{ {call}; return global::Varcom.Contracts.CommandResult.Ok(); }}" : call;
		metadata.Command(method, memberId, Info(attr, parameters, true));
		var info = Info(attr, parameters, false);
		registrations.Add($"registry.RegisterMethod({info}, args => {body})");
		return true;
	}

	private static bool AddVariable(List<Diagnostic> diagnostics, ISymbol member, AttributeData attr, List<string> registrations,
		CommandMetadataGenerator metadata, int memberId)
	{
		ITypeSymbol type;
		bool readOnly;
		if (member is IPropertySymbol p
		    && p.GetMethod?.DeclaredAccessibility == Accessibility.Public
		    && !p.IsIndexer
		    && !p.ReturnsByRef
		    && !p.ReturnsByRefReadonly)
		{
			type = p.Type;
			readOnly = p.SetMethod?.DeclaredAccessibility != Accessibility.Public || p.SetMethod.IsInitOnly;
		}
		else if (member is IFieldSymbol f && f.DeclaredAccessibility == Accessibility.Public)
		{
			type = f.Type;
			readOnly = f.IsReadOnly || f.IsConst;
		}
		else
		{
			Report(diagnostics, member, "Var needs a public readable property or field.");
			return false;
		}

		if (member.IsStatic || !Supported(type))
		{
			Report(diagnostics, member, "Var needs a supported instance value: CmdString, bool, int, float, double or enum.");
			return false;
		}

		if (!Name(diagnostics, member, attr))
			return false;

		var access = "owner.@" + member.Name;
		var setter = readOnly ? "" : $", value => {{ {access} = value; return global::Varcom.Contracts.CommandResult.Ok(); }}";
		var name = Text(attr, 0);
		var description = Text(attr, 1);
		var valueType = $"typeof({Type(type)})";
		var isReadOnly = readOnly ? "true" : "false";
		var variable = CommandMetadataGenerator.VariableInfo(name, description, valueType, isReadOnly);
		var info = CommandMetadataGenerator.Info(name, description,
			CommandMetadataGenerator.Parameter(Literal("value"), valueType, "true"));
		metadata.Variable(member, memberId, info, variable);
		var variableInfo =
			$"new global::Varcom.Contracts.VariableInfo({name}, {Literal("")}, {valueType}, {isReadOnly})";
		registrations.Add($"registry.RegisterVariable<{Type(type)}>({variableInfo}, () => {access}{setter})");
		return true;
	}

	private static bool Parameters(List<Diagnostic> diagnostics, ISymbol owner, IParameterSymbol[] parameters)
	{
		if (parameters.Any(p => !Supported(p.Type) || p.RefKind != RefKind.None || p.IsParams))
		{
			Report(diagnostics, owner,
				"Supported arguments are CmdString, bool, int, float, double and enum; ref/out/in and params are not supported.");
			return false;
		}

		if (parameters.Length < 2) return true;

		var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var parameter in parameters)
		{
			if (names.TryGetValue(parameter.Name, out var previous))
			{
				var error = Error(parameter,
					$"Parameter '{parameter.Name}' conflicts with '{previous}'. Command parameter names must be unique ignoring case.");
				// A command constructor is checked for both metadata and handler registration.
				if (!diagnostics.Any(d => d.Location.Equals(error.Location) && d.GetMessage() == error.GetMessage()))
					diagnostics.Add(error);
				return false;
			}

			names.Add(parameter.Name, parameter.Name);
		}

		return true;
	}

	private static bool Supported(ITypeSymbol type) => type.TypeKind == TypeKind.Enum ||
	                                                   type.ToDisplayString() == "Varcom.Contracts.CmdString" || type.SpecialType is
		                                                   SpecialType.System_Boolean or SpecialType.System_Int32
		                                                   or SpecialType.System_Single
		                                                   or SpecialType.System_Double;

	private static string Info(AttributeData attr, IParameterSymbol[] parameters, bool metadata)
	{
		var name = Text(attr, 0);
		if (metadata)
			return CommandMetadataGenerator.Info(name, Text(attr, 1), parameters.Select(p =>
				CommandMetadataGenerator.Parameter(Literal(p.Name), $"typeof({Type(p.Type)})",
					p.HasExplicitDefaultValue ? "true" : "false", Default(p))).ToArray());

		return $"new global::Varcom.Contracts.CommandInfo({name}, {Literal("")}, new global::Varcom.Contracts.CommandParameter[] "
		       + $"{{ {string.Join(", ", parameters.Select(Parameter))} }})";
	}

	private static string Parameter(IParameterSymbol parameter)
	{
		var optional = parameter.HasExplicitDefaultValue ? "true" : "false";
		return $"global::Varcom.Contracts.CommandParameter.Create<{Type(parameter.Type)}>({Literal(parameter.Name)}, {optional}, {Default(parameter)})";
	}

	private static string Arguments(IParameterSymbol[] parameters) =>
		string.Join(", ", parameters.Select((p, i) => $"args.Get<{Type(p.Type)}>({i})"));

	private static string Default(IParameterSymbol parameter)
	{
		if (!parameter.HasExplicitDefaultValue || parameter.ExplicitDefaultValue == null)
			return "null";
		var value = parameter.ExplicitDefaultValue;
		if (value is string s)
			return Literal(s);
		if (value is bool b)
			return b ? "true" : "false";
		if (value is float f)
			return float.IsNaN(f) ? "float.NaN" :
				float.IsPositiveInfinity(f) ? "float.PositiveInfinity" :
				float.IsNegativeInfinity(f) ? "float.NegativeInfinity" : f.ToString("R", CultureInfo.InvariantCulture) + "F";
		if (value is double d)
			return double.IsNaN(d) ? "double.NaN" :
				double.IsPositiveInfinity(d) ? "double.PositiveInfinity" :
				double.IsNegativeInfinity(d) ? "double.NegativeInfinity" : d.ToString("R", CultureInfo.InvariantCulture) + "D";
		var literal = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null";
		return parameter.Type.TypeKind == TypeKind.Enum ? $"({Type(parameter.Type)})({literal})" : literal;
	}

	internal static AttributeData? Attribute(ISymbol symbol, string name) => symbol.GetAttributes()
		.FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Varcom." + name + "Attribute");

	private static string Type(ITypeSymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
	private static string Literal(string text) => SymbolDisplay.FormatLiteral(text, true);

	private static string Text(AttributeData attr, int index) =>
		Literal(attr.ConstructorArguments.Length > index ? attr.ConstructorArguments[index].Value as string ?? "" : "");

	internal static string Safe(string text) => "Assembly_" + new string(text.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

	private static bool Name(List<Diagnostic> diagnostics, ISymbol symbol, AttributeData attr)
	{
		var name = attr.ConstructorArguments.FirstOrDefault().Value as string;
		var start = !string.IsNullOrEmpty(name) && (name![0] == '+' || name[0] == '-') ? 1 : 0;
		if (name == null || name.Length <= start || !AsciiLetter(name[start]) ||
		    name.Skip(start + 1).Any(c => !AsciiLetter(c) && !(c >= '0' && c <= '9') && c != '_' && c != '.'))
		{
			Report(diagnostics, symbol,
				"Command names must use ASCII letters, digits, underscore or dot, starting with a letter (optionally prefixed by + or -).");
			return false;
		}

		return true;
	}

	private static bool AsciiLetter(char c) => c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z';

	internal static void Report(List<Diagnostic> diagnostics, ISymbol symbol, string message) =>
		diagnostics.Add(Error(symbol, message));

	internal static Diagnostic Error(ISymbol symbol, string message) =>
		Diagnostic.Create(Invalid, symbol.Locations.FirstOrDefault(), message);
}
