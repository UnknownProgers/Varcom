#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;

namespace Varcom;

/// <summary>Registers a generated owner or module atomically; rolls back if one registration fails.</summary>
public static class RegistrationGroup
{
	public static IDisposable Create(params Func<IDisposable>[] registrations)
	{
		ArgumentNullException.ThrowIfNull(registrations);
		var added = new List<IDisposable>();
		try
		{
			foreach (var register in registrations)
			{
				ArgumentNullException.ThrowIfNull(register);
				added.Add(register() ?? throw new InvalidOperationException("Registration factory returned null."));
			}

			return new Group(added);
		}
		catch (Exception creationError)
		{
			DisposeAll(added, creationError);
			throw;
		}
	}

	private static void DisposeAll(List<IDisposable> items, Exception? creationError = null)
	{
		List<Exception>? failures = null;
		for (var i = items.Count - 1; i >= 0; i--)
		{
			try
			{
				items[i].Dispose();
			}
			catch (Exception error)
			{
				(failures ??= new List<Exception>()).Add(error);
			}
		}

		if (failures == null) return;
		if (creationError != null) failures.Insert(0, creationError);
		if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
		throw new AggregateException(failures);
	}

	private sealed class Group(List<IDisposable> registrations) : IDisposable
	{
		private List<IDisposable>? _registrations = registrations;

		public void Dispose()
		{
			var items = _registrations;
			_registrations = null;
			if (items == null) return;
			DisposeAll(items);
		}
	}
}
