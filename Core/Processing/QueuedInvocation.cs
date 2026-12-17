#nullable enable

using Varcom.Bindings;
using Varcom.Contracts;
using Varcom.Parsing;

namespace Varcom.Processing;

// Text calls own tokens, never registrations; typed calls reference processor-owned payload storage.
internal readonly struct QueuedInvocation
{
	private readonly CommandInvocation _text;
	private readonly ICommandBuffer? _typedBuffer;
	private readonly TokenArrayPool? _tokenOwner;

	private QueuedInvocation(CommandInvocation text, ICommandBuffer? typedBuffer, TokenArrayPool? tokenOwner = null)
	{
		_text = text;
		_typedBuffer = typedBuffer;
		_tokenOwner = tokenOwner;
	}

	internal static QueuedInvocation FromText(CommandInvocation text, TokenArrayPool? tokenOwner = null) =>
		new(text, null, tokenOwner);

	internal static QueuedInvocation FromTyped(ICommandBuffer buffer) => new(default, buffer);

	internal CommandResult Execute(CommandRegistry registry, ArgumentBuffer buffer)
	{
		if (_typedBuffer != null)
			return _typedBuffer.ExecuteNext(registry);

		if (!_text.IsValid)
			return CommandResult.Fail(CommandErrorCode.InvalidSyntax, "Empty command.");

		if (!registry.TryGet(buffer.Decode(_text.Name), out var binding))
			return CommandResult.Fail(CommandErrorCode.UnknownCommand, "Unknown command.");

		var count = _text.ArgumentCount;
		if (count == 0 && binding.Arguments.AcceptsEmpty)
			return binding.Execute(buffer);

		if (binding is IVariableBinding variable && variable.VariableInfo.IsReadOnly && count != 0)
			return CommandResult.Fail(variable.ReadOnlyError);

		try
		{
			var error = binding.Arguments.Parse(_text, buffer);
			return error.Code != CommandErrorCode.None
				? CommandResult.Fail(error)
				: binding.Execute(buffer);
		}
		finally
		{
			// A partial parse or a throwing delegate can also leave text references behind.
			buffer.ClearValues();
		}
	}

	internal void Release() => _tokenOwner?.Return(_text);
}
