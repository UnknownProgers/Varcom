using System;
using Varcom.Contracts;
using Xunit;
using static Varcom.Tests.TestCommands;

namespace Varcom.Tests;

[Collection("Allocation tests")]
public sealed class EnumParsingTests
{
	private enum Mode { Low = 1, Medium = 2, High = 3 }

	[Flags]
	private enum Access : sbyte { None = 0, Read = 1, Write = 2, Admin = -128, All = -1 }

	[Flags]
	private enum Wide : ulong { Pair = 3, Top = 1UL << 63 }

	[Theory]
	[InlineData("Low,Medium", false)]
	[InlineData("Low,Low", false)]
	[InlineData("4", false)]
	[InlineData("3", true)]
	[InlineData("high", true)]
	public void OrdinaryEnumsRequireOneDeclaredValue(string input, bool valid)
	{
		var registry = new CommandRegistry();
		var mode = Mode.Low;
		using var binding = registry.RegisterVariable(new("mode", "", typeof(Mode), false), () => mode, v =>
		{
			mode = v;
			return CommandResult.Ok();
		});
		var processor = new CommandProcessor(registry);
		processor.Enqueue("mode " + input);
		var result = Assert.Single(Collect(processor));
		Assert.Equal(valid ? CommandErrorCode.None : CommandErrorCode.InvalidArguments, result.Error.Code);
		Assert.Equal(valid ? Mode.High : Mode.Low, mode);
	}

	[Fact]
	public void FlagsAcceptDeclaredValuesAndCombinationsOnly()
	{
		Check<Access>("Read,write", Access.Read | Access.Write);
		Check<Access>("\"Read, Write\"", Access.Read | Access.Write);
		Check<Access>("3", Access.Read | Access.Write);
		Check<Access>("0", Access.None);
		Check<Access>("-1", Access.All);
		Check<Access>("-127", Access.Admin | Access.Read);
		Check<Access>("Read,Unknown", null);
		Check<Access>("5", null);
		Check<Access>("128", null);
		Check<Wide>("0", null);
		Check<Wide>("1", null);
		Check<Wide>("9223372036854775811", Wide.Top | Wide.Pair);
	}

	private static void Check<T>(string text, T? expected) where T : struct, Enum
	{
		var registry = new CommandRegistry();
		T? received = null;
		using var binding = registry.RegisterMethod(new("set", "", [new("value", typeof(T))]), args =>
		{
			received = args.Get<T>(0);
			return CommandResult.Ok();
		});
		var processor = new CommandProcessor(registry);
		processor.Enqueue("set " + text);
		var result = Assert.Single(Collect(processor));
		Assert.Equal(expected.HasValue ? CommandErrorCode.None : CommandErrorCode.InvalidArguments, result.Error.Code);
		Assert.Equal(expected, received);
	}

	[Fact]
	[Trait("Category", "Allocations")]
	public void WarmedFlagCombinationsDoNotAllocate()
	{
		var registry = new CommandRegistry();
		var calls = 0;
		using var binding = registry.RegisterMethod(new("set", "", [new("value", typeof(Access))]), _ =>
		{
			calls++;
			return CommandResult.Ok();
		});
		var processor = new CommandProcessor(registry);
		const string script = "set Read,Write; set 3; set 5";
		processor.Enqueue(script);
		processor.Update();
		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 1000; i++)
		{
			processor.Enqueue(script);
			processor.Update();
		}
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(2002, calls);
		Assert.Equal(0L, allocated);
	}
}
