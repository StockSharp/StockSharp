namespace StockSharp.Tests;

using Ecng.Compilation;

using StockSharp.Algo.Compilation;

[TestClass]
public class CodeInfoTests : BaseTestClass
{
	/// <summary>Two public types may share a file name but only one implements the contract.</summary>
	[TestMethod]
	[Timeout(30_000, CooperativeCancellation = true)]
	public async Task MatchCompatibleExportWithTheRequestedName()
	{
		using var code = new CodeInfo
		{
			Text = "namespace First { public class Example { } } namespace Second { public class Example { } } public class Extra { }",
		};
		code.AssemblyReferences.Clear();
		code.AssemblyReferences.Add(new() { FileName = typeof(object).Assembly.Location });

		var errors = await code.CompileAsync(null, "Example", CancellationToken);
		IsFalse(errors.ErrorsOnly().Any(), string.Join(Environment.NewLine, errors));
		var first = code.ObjectType.FullName;
		var calls = new List<string>();
		errors = await code.CompileAsync(t =>
		{
			calls.Add(t.Name);
			return t.FullName != first;
		}, "example", CancellationToken);
		IsFalse(errors.ErrorsOnly().Any(), string.Join(Environment.NewLine, errors));
		AreNotEqual(first, code.ObjectType.FullName);
		AreEqual("Example", code.ObjectType.Name);
		IsTrue(calls.All(n => n == "Example"));
	}

	/// <summary>Record binding evidence before the collectible context disappears.</summary>
	[TestMethod]
	[Timeout(30_000, CooperativeCancellation = true)]
	public async Task RejectedExportReportsContextAndCompatibility()
	{
		using var code = new CodeInfo { Text = "namespace Test { public class Sample { } public class Other { } }" };
		code.AssemblyReferences.Clear();
		code.AssemblyReferences.Add(new() { FileName = typeof(object).Assembly.Location });
		var calls = 0;
		var errors = await code.CompileAsync(t => { calls++; return t.IsValueType; }, "Sample", CancellationToken);
		var message = errors.ErrorsOnly().Single().Message;
		AreEqual(1, calls, "Diagnostics must not evaluate the compatibility predicate again.");
		foreach (var part in new[] { "Test.Sample", "Test.Other", "System.Object", "AssemblyLoadContext", "isTypeCompatible=False" })
			IsTrue(message.Contains(part), message);
		IsNull(code.ObjectType);
		IsFalse(code.IsCompilable);
	}

	[TestMethod]
	[Timeout(30_000, CooperativeCancellation = true)]
	public async Task MissingOrIncompatibleTypeIsACompilationError()
	{
		using var code = new CodeInfo { Text = "public class Example { } public struct Other { }" };
		code.AssemblyReferences.Clear();
		code.AssemblyReferences.Add(new() { FileName = typeof(object).Assembly.Location });
		var compiled = 0;
		code.Compiled += () => compiled++;

		var errors = await code.CompileAsync(t => t.IsClass, "Example", CancellationToken);
		IsFalse(errors.ErrorsOnly().Any(), string.Join(Environment.NewLine, errors));
		AreEqual("Example", code.ObjectType.Name);
		IsTrue(code.IsCompilable);

		foreach (var name in new[] { "Missing", "Other" })
		{
			errors = await code.CompileAsync(t => t.IsClass, name, CancellationToken);
			IsTrue(errors.ErrorsOnly().Any(e => e.Message.Contains(name)), string.Join(Environment.NewLine, errors));
			IsNull(code.ObjectType);
			IsFalse(code.IsCompilable);
		}

		errors = await code.CompileAsync(t => t.IsClass, null, CancellationToken);
		IsFalse(errors.ErrorsOnly().Any(), string.Join(Environment.NewLine, errors));
		AreEqual("Example", code.ObjectType.Name);
		AreEqual(2, compiled);
	}
}
