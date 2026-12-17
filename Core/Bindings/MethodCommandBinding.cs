#nullable enable

using System;
using Varcom.Contracts;
using Varcom.Parsing;

namespace Varcom.Bindings;

internal sealed class MethodCommandBinding(CommandInfo info, Func<CommandArguments, CommandResult> invoke) : CommandBinding(info)
{
	private Func<CommandArguments, CommandResult>? _invoke = invoke;

	protected override CommandResult ExecuteCore(ArgumentBuffer buffer) =>
		buffer.Invoke(Arguments, _invoke!);

	protected override void Release() => _invoke = null;
}
