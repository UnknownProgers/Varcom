using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Varcom.Generators;

internal static class CommandModuleGenerator
{
	internal sealed class Analysis
	{
		internal readonly List<Diagnostic> Diagnostics = new();
		internal readonly List<Module> Modules = new();
	}

	// Only value data crosses the cache boundary. Never reuse symbols from a previous compilation.
	internal sealed class Module(string hint, string ns, string name, string modifiers,
		(string Type, string Registration)[] owners) : IEquatable<Module>
	{
		internal string Hint { get; } = hint;
		internal string Namespace { get; } = ns;
		internal string Name { get; } = name;
		internal string Modifiers { get; } = modifiers;
		internal (string Type, string Registration)[] Owners { get; } = owners;

		public bool Equals(Module? other) => other != null && Hint == other.Hint && Namespace == other.Namespace
			&& Name == other.Name && Modifiers == other.Modifiers && Owners.SequenceEqual(other.Owners);

		public override bool Equals(object? obj) => Equals(obj as Module);
		public override int GetHashCode() => Hint.GetHashCode();
	}

	internal static Analysis Analyze(Compilation compilation, INamedTypeSymbol[] modules,
		IReadOnlyList<INamedTypeSymbol> owners)
	{
		var result = new Analysis();
		var diagnostics = result.Diagnostics;
		var registrationType = "global::Varcom.Generated." + CommandGenerator.Safe(compilation.AssemblyName ?? "Application") +
		                       ".CommandRegistration";
		if (modules.Length == 0)
		{
			if (owners.Count != 0)
				CommandGenerator.Report(diagnostics, owners[0],
					"Declare at least one partial class with [CmdModule] to group command registrations.");
			return result;
		}

		HashSet<INamedTypeSymbol>? localOwners = null;
		var index = 0;
		foreach (var module in modules.OrderBy(Type, StringComparer.Ordinal))
		{
			if (!ValidModule(diagnostics, module)) continue;
			var attr = module.GetAttributes().First(a => a.AttributeClass?.ToDisplayString() == "Varcom.CmdModuleAttribute");
			if (attr.ConstructorArguments.Length != 1 || attr.ConstructorArguments[0].Kind != TypedConstantKind.Array)
			{
				CommandGenerator.Report(diagnostics, module, "CmdModule requires a list of owner types.");
				continue;
			}

			var types = attr.ConstructorArguments[0];
			if (types.IsNull)
			{
				CommandGenerator.Report(diagnostics, module, "CmdModule owner list cannot be null.");
				continue;
			}

			var names = new Dictionary<string, ISymbol>(StringComparer.OrdinalIgnoreCase);
			var selected = new List<(string Type, string Registration)>();
			var valid = true;
			// Automatic selection already contains distinct, validated local owners.
			var automatic = types.Values.IsEmpty;
			var seen = automatic ? null : new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
			if (!automatic) localOwners ??= new HashSet<INamedTypeSymbol>(owners, SymbolEqualityComparer.Default);
			var requested = automatic ? owners.Cast<ITypeSymbol?>() : types.Values.Select(v => v.Value as ITypeSymbol);
			foreach (var requestedType in requested)
			{
				if (requestedType is not INamedTypeSymbol owner || owner.TypeKind != TypeKind.Class || owner.IsGenericType ||
				    owner.ContainingType != null || owner.DeclaredAccessibility != Accessibility.Public)
				{
					CommandGenerator.Report(diagnostics, module,
						"CmdModule members must be public non-generic top-level owners with generated registration.");
					valid = false;
					continue;
				}

				if (seen != null && seen.Contains(owner))
				{
					CommandGenerator.Report(diagnostics, module, $"CmdModule lists '{owner.Name}' more than once.");
					valid = false;
					continue;
				}

				var target = automatic || localOwners!.Contains(owner)
					? registrationType
					: ExternalRegistration(compilation, owner);
				if (target == null)
				{
					CommandGenerator.Report(diagnostics, module, $"'{owner.Name}' has no available generated registration.");
					valid = false;
					continue;
				}

				foreach (var (name, member) in Bindings(owner))
				{
					if (!names.TryGetValue(name, out var first))
					{
						names.Add(name, member);
						continue;
					}

					var location = member.Locations.FirstOrDefault(l => l.IsInSource) ?? module.Locations.First();
					var related = first.Locations.Where(l => l.IsInSource).Take(1);
					diagnostics.Add(Diagnostic.Create(CommandGenerator.Invalid, location, related, null,
						$"Module '{module}' registers '{name}' more than once through '{first}' and '{member}'. " +
						"Command and variable names must be unique ignoring case."));
					valid = false;
				}

				seen?.Add(owner);
				selected.Add((Type(owner), target));
			}

			if (!valid) continue;
			// Explicit lists retain their declared order; automatic selection is sorted by full type name.
			var ns = module.ContainingNamespace.IsGlobalNamespace
				? ""
				: module.ContainingNamespace
					.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "");
			result.Modules.Add(new Module($"Varcom.Module.{index++}.g.cs", ns, module.Name,
				module.DeclaredAccessibility == Accessibility.Public ? "public partial" : "internal partial", selected.ToArray()));
		}

		return result;
	}

	private static IEnumerable<(string Name, ISymbol Member)> Bindings(INamedTypeSymbol owner)
	{
		var handler = CommandGenerator.Attribute(owner, "CmdHandler");
		if (handler?.ConstructorArguments.FirstOrDefault().Value is INamedTypeSymbol command &&
		    CommandGenerator.Attribute(command, "Cmd")?.ConstructorArguments.FirstOrDefault().Value is string commandName)
			yield return (commandName, owner);

		foreach (var member in owner.GetMembers())
		{
			var attribute = member switch
			{
				IMethodSymbol => CommandGenerator.Attribute(member, "Cmd"),
				IPropertySymbol or IFieldSymbol => CommandGenerator.Attribute(member, "Var"),
				_ => null
			};
			if (attribute?.ConstructorArguments.FirstOrDefault().Value is string name)
				yield return (name, member);
		}
	}

	private static bool ValidModule(List<Diagnostic> diagnostics, INamedTypeSymbol module)
	{
		if (module.TypeKind != TypeKind.Class || module.IsFileLocal || module.IsRecord || module.IsStatic || module.IsAbstract ||
		    module.IsGenericType ||
		    module.ContainingType != null || module.BaseType?.SpecialType != SpecialType.System_Object ||
		    module.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is not ClassDeclarationSyntax syntax ||
		                                              !syntax.Modifiers.Any(SyntaxKind.PartialKeyword)))
		{
			CommandGenerator.Report(diagnostics, module,
				"CmdModule must be a non-abstract, non-generic top-level partial class without a base class.");
			return false;
		}

		if (module.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Varcom.CmdHandlerAttribute") ||
		    module.GetMembers().Any(m => m.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() is
			    "Varcom.CmdAttribute" or "Varcom.VarAttribute")))
		{
			CommandGenerator.Report(diagnostics, module, "CmdModule cannot also be a command owner or handler.");
			return false;
		}

		if (module.InstanceConstructors.Any(c => !c.IsImplicitlyDeclared) || module.GetMembers("Dispose").Length != 0 ||
		    module.GetMembers().OfType<IMethodSymbol>().Any(m => m.ExplicitInterfaceImplementations.Any(i =>
			    i.Name == "Dispose" && i.ContainingType.ToDisplayString() == "System.IDisposable")) ||
		    module.GetMembers("_varcomRegistration").Length != 0)
		{
			CommandGenerator.Report(diagnostics, module,
				"CmdModule generates its constructor, Dispose and _varcomRegistration; do not declare them manually.");
			return false;
		}

		return true;
	}

	private static string? ExternalRegistration(Compilation compilation, INamedTypeSymbol owner)
	{
		if (SymbolEqualityComparer.Default.Equals(owner.ContainingAssembly, compilation.Assembly)) return null;
		var registration =
			compilation.GetTypeByMetadataName("Varcom.Generated." + CommandGenerator.Safe(owner.ContainingAssembly.Name) +
			                                  ".CommandRegistration");
		if (registration?.DeclaredAccessibility != Accessibility.Public) return null;
		return registration.GetMembers("Register")
			.OfType<IMethodSymbol>()
			.Any(m => m.IsStatic && !m.IsGenericMethod &&
			          m.DeclaredAccessibility == Accessibility.Public &&
			          m.Parameters.Length == 2 &&
			          m.Parameters[0].Type.ToDisplayString() ==
			          "Varcom.CommandRegistry" &&
			          SymbolEqualityComparer.Default.Equals(
				          m.Parameters[1].Type, owner) &&
			          m.ReturnType.ToDisplayString() == "System.IDisposable")
			? Type(registration)
			: null;
	}

	internal static void Emit(SourceProductionContext context, Module module)
	{
		var ns = module.Namespace;
		var namespaceDeclaration = ns.Length == 0 ? "" : $"namespace {ns};";
		var parameters = string.Join(",\n", new[] { "        global::Varcom.CommandRegistry registry" }
			.Concat(module.Owners.Select((owner, i) => $"        {owner.Type} owner{i}")));
		var registrations = string.Join(",\n", module.Owners.Select((owner, i) =>
			$"            () => {owner.Registration}.Register(registry, owner{i})"));

		var source = $$"""
		               // <auto-generated/>
		               #nullable enable
		               {{namespaceDeclaration}}

		               {{module.Modifiers}} class @{{module.Name}} : global::System.IDisposable
		               {
		                   private global::System.IDisposable? _varcomRegistration;

		                   public @{{module.Name}}(
		               {{parameters}})
		                   {
		                       _varcomRegistration = global::Varcom.RegistrationGroup.Create(
		               {{registrations}});
		                   }

		                   public void Dispose()
		                   {
		                       var registration = _varcomRegistration;
		                       _varcomRegistration = null;
		                       registration?.Dispose();
		                   }
		               }
		               """;
		context.AddSource(module.Hint, source);
	}

	private static string Type(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
}
