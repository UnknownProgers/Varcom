#nullable enable

using System;
using System.Collections.Generic;
using Varcom.Contracts;
using Varcom.Parsing;

namespace Varcom;

internal sealed class ArgumentParser
{
	private readonly int _requiredCount;
	private readonly ValueParser[] _parsers;
	private readonly CommandValue[] _defaults;
	private readonly CommandError[] _missingErrors;
	private readonly CommandError[] _invalidErrors;
	private int Count => _parsers.Length;
	internal bool AcceptsEmpty => _requiredCount == 0;

	internal ArgumentParser(IReadOnlyList<CommandParameter> parameters)
	{
		_parsers = new ValueParser[parameters.Count];
		_defaults = new CommandValue[parameters.Count];
		_missingErrors = new CommandError[parameters.Count];
		_invalidErrors = new CommandError[parameters.Count];
		for (var i = 0; i < parameters.Count; i++)
		{
			// Registration guarantees that all required parameters come first.
			if (!parameters[i].IsOptional) _requiredCount++;
			// A record copy can change ValueType while retaining the generated parser.
			var parser = parameters[i].Parser;
			_parsers[i] = parser != null && parser.ValueType == parameters[i].ValueType
				? parser
				: ValueParser.Create(parameters[i].ValueType);
			_defaults[i] = _parsers[i].Default(parameters[i].DefaultValue);
			_missingErrors[i] = new(CommandErrorCode.InvalidArguments, $"Missing argument '{parameters[i].Name}'.", parameters[i].Name);
			_invalidErrors[i] = new(CommandErrorCode.InvalidArguments,
				$"Expected {parameters[i].ValueType.Name} for '{parameters[i].Name}'.", parameters[i].Name);
		}
	}

	internal static bool Supports(Type type) => type == typeof(CmdString)
		|| type == typeof(bool)
		|| type == typeof(int)
		|| type == typeof(float)
		|| type == typeof(double)
		|| type.IsEnum;

	internal T GetDefault<T>(int index) where T : struct
	{
		if ((uint)index >= (uint)Count)
			throw new ArgumentOutOfRangeException(nameof(index));

		return _defaults[index].Get<T>();
	}

	internal CommandError Parse(CommandInvocation invocation, ArgumentBuffer buffer)
	{
		// Preserve the diagnostic priority: excess arguments, conversion errors, missing arguments.
		var count = invocation.ArgumentCount;
		if (count > Count) return new(CommandErrorCode.InvalidArguments, "Too many arguments.");

		var values = buffer.Prepare(count);
		for (var i = 0; i < count; i++)
			if (!_parsers[i].TryParse(invocation.GetArgument(i), buffer, out values[i]))
				return _invalidErrors[i];

		return count < _requiredCount ? _missingErrors[count] : default;
	}
}
