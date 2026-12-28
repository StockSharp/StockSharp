namespace StockSharp.Tests;

using Ecng.Compilation;

using StockSharp.Algo.Compilation;

[TestClass]
public class CodeInfoTests : BaseTestClass
{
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
