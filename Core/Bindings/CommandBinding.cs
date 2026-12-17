#nullable enable

using Varcom.Contracts;
using Varcom.Parsing;

namespace Varcom.Bindings;

internal abstract class CommandBinding(CommandInfo info)
{
	internal CommandInfo Info { get; } = info;
	internal bool IsActive { get; private set; } = true;

	internal ArgumentParser Arguments { get; } = new(info.Parameters);

	internal CommandResult Execute(CommandInvocation invocation, ArgumentBuffer buffer) =>
		IsActive ? ExecuteCore(invocation, buffer) : Unavailable();

	internal void Deactivate()
	{
		if (!IsActive)
			return;

		IsActive = false;
		Release();
	}

	protected abstract CommandResult ExecuteCore(CommandInvocation invocation, ArgumentBuffer buffer);
	protected abstract void Release();

	internal static CommandResult Unavailable() => CommandResult.Fail(new CommandError(
		CommandErrorCode.Unavailable, "The command registration has been disposed."));
}
