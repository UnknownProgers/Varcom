using Varcom.Contracts;

namespace Varcom.Benchmarks;

[Cmd("small")]
public readonly record struct SmallCommand(int Value) : ICommand;
[CmdHandler(typeof(SmallCommand))]
public sealed class SmallHandler : ICommandHandler<SmallCommand>
{
	public long Sum { get; private set; }

	public CommandResult Handle(in SmallCommand command)
	{
		Sum += command.Value;
		return CommandResult.Ok();
	}
}
[Cmd("large")]
public readonly record struct LargeCommand(int A, int B, int C, int D, int E, int F, int G, int H, CmdString Label) : ICommand;
[CmdHandler(typeof(LargeCommand))]
public sealed class LargeHandler : ICommandHandler<LargeCommand>
{
	public long Sum { get; private set; }

	public CommandResult Handle(in LargeCommand command)
	{
		Sum += command.A;
		return CommandResult.Ok();
	}
}
public sealed class BenchmarkOwner
{
	[Var("number")] public int Number { get; set; } = 12345;
	public long Calls { get; private set; }
	public CmdString LastText { get; private set; }

	[Cmd("ping")]
	public void Ping() => Calls++;

	[Cmd("one")]
	public void One(int value) => Calls += value;

	[Cmd("day")]
	public void Day(System.DayOfWeek value) => Calls += (int)value;

	[Cmd("wide")]
	public void Wide(
		int a1, int a2, int a3, int a4, int a5, int a6, int a7, int a8,
		int b1, int b2, int b3, int b4, int b5, int b6, int b7, int b8,
		int c1, int c2, int c3, int c4, int c5, int c6, int c7, int c8,
		int d1, int d2, int d3, int d4, int d5, int d6, int d7, int d8) =>
		Calls += a1 + a2 + a3 + a4 + a5 + a6 + a7 + a8
		         + b1 + b2 + b3 + b4 + b5 + b6 + b7 + b8
		         + c1 + c2 + c3 + c4 + c5 + c6 + c7 + c8
		         + d1 + d2 + d3 + d4 + d5 + d6 + d7 + d8;

	[Cmd("echo")]
	public void Echo(CmdString text)
	{
		LastText = text;
		Calls += text.Length;
	}

	[Cmd("many")]
	public void Many(int a = 1, int b = 2, int c = 3, int d = 4, int e = 5, int f = 6, int g = 7, int h = 8) =>
		Calls += a + b + c + d + e + f + g + h;
}
[CmdModule]
public sealed partial class BenchmarkCommandsModule
{
}
