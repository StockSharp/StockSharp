namespace StockSharp.Tests;

using StockSharp.Localization;

[TestClass]
public class PathsTests : BaseTestClass
{
	[TestMethod]
	public void GetNuGetGlobalPackagesFolder_ReturnsValidPath()
	{
		var path = Paths.GetNuGetGlobalPackagesFolder();

		path.AssertNotNull();
		IsNotEmpty(path);
		Path.IsPathRooted(path).AssertTrue();
	}

	[TestMethod]
	public void GetHistoryDataPath_WithNuGetFolder()
	{
		var packagesFolder = Paths.GetNuGetGlobalPackagesFolder();

		// May return null if stocksharp.samples.historydata is not installed
		var historyPath = Paths.GetHistoryDataPath(packagesFolder);

		if (historyPath == null)
			Fail("stocksharp.samples.historydata is not installed. It is a test dependency, not an option: without it these checks verify nothing.");

		Path.IsPathRooted(historyPath).AssertTrue();
		historyPath.ContainsIgnoreCase("HistoryData").AssertTrue();
	}

	[TestMethod]
	public void GetHistoryDataPath_WithNonExistentFolder()
	{
		var fileSystem = Helper.FileSystem;
		var root = fileSystem.GetSubTemp();
		fileSystem.CreateDirectory(Path.Combine(root, "packages", "stocksharp.samples.historydata", "1.0.0", "HistoryData"));
		var nonExistentPath = Path.Combine(root, "missing");

		var historyPath = Paths.GetHistoryDataPath(nonExistentPath);

		historyPath.AssertNull();
	}

	[TestMethod]
	public void HistoryDataPath_IsValidIfPackageInstalled()
	{
		// HistoryDataPath is initialized in static constructor
		// It will be null if package is not installed
		if (Paths.HistoryDataPath == null)
			Fail("stocksharp.samples.historydata is not installed. It is a test dependency, not an option: without it these checks verify nothing.");

		Path.IsPathRooted(Paths.HistoryDataPath).AssertTrue();
		Directory.Exists(Paths.HistoryDataPath).AssertTrue();
	}

	[TestMethod]
	public void HistoryDataPath_ContainsDefaultSecurities()
	{
		if (Paths.HistoryDataPath == null)
			Fail("stocksharp.samples.historydata is not installed. It is a test dependency, not an option: without it these checks verify nothing.");

		// Securities are grouped by first character: SomePath\T\TONUSDT@BNBFT
		var sec1 = Paths.HistoryDefaultSecurity;  // BTCUSDT@BNBFT
		var sec2 = Paths.HistoryDefaultSecurity2; // TONUSDT@BNBFT

		var path1 = Path.Combine(Paths.HistoryDataPath, sec1[0].ToString(), sec1);
		var path2 = Path.Combine(Paths.HistoryDataPath, sec2[0].ToString(), sec2);

		Directory.Exists(path1).AssertTrue();
		Directory.Exists(path2).AssertTrue();
	}

	[TestMethod]
	public async Task Serialize_CreatesMissingDirectory()
	{
		// Real LocalFileSystem so the missing-parent behaviour is actually exercised; all filesystem
		// access goes through IFileSystem.
		var fileSystem = LocalFileSystem.Instance;

		var dir = Path.Combine(Path.GetTempPath(), "ss_paths_" + Guid.NewGuid().ToString("N"));
		var path = Path.Combine(dir, "sub", "cache.bin");

		try
		{
			var settings = new SettingsStorage();
			settings.Set("x", 42);

			// The regression is HERE: without the fix this throws DirectoryNotFoundException because the
			// parent folder does not exist and OpenWrite does not create it. The fix creates it first.
			await settings.SerializeAsync(fileSystem, path, true, CancellationToken);

			// The fix created the missing folder and the file was written into it.
			fileSystem.DirectoryExists(dir).AssertTrue();
			fileSystem.FileExists(path).AssertTrue();
		}
		finally
		{
			if (fileSystem.DirectoryExists(dir))
				fileSystem.DeleteDirectory(dir, true);
		}
	}

	/// <summary>
	/// Opening a file for writing empties it, so cancellation that arrives after that point does not
	/// stop the write: the file ends up holding what was being saved, not nothing.
	/// </summary>
	[TestMethod]
	public async Task Serialize_CancelledOnceTheFileIsOpen_StillWritesIt()
	{
		var fs = new HookedFileSystem(new MemoryFileSystem());
		const string file = "/settings.json";

		await new SettingsStorage().Set("value", 1).SerializeAsync(fs, file, true, CancellationToken);

		using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);

		fs.Opening = (_, access) =>
		{
			if (access != FileAccess.Read)
				cts.Cancel();
		};

		await new SettingsStorage().Set("value", 2).SerializeAsync(fs, file, true, cts.Token);

		fs.Opening = null;

		var read = await file.DeserializeAsync<SettingsStorage>(fs, CancellationToken);

		read.AssertNotNull();
		read.GetValue<int>("value").AssertEqual(2);
	}

	/// <summary>
	/// The same promise for the culture-invariant form.
	/// </summary>
	[TestMethod]
	public async Task SerializeInvariant_CancelledOnceTheFileIsOpen_StillWritesIt()
	{
		var fs = new HookedFileSystem(new MemoryFileSystem());
		const string file = "/settings.json";

		await new SettingsStorage().Set("value", 1).SerializeInvariantAsync(fs, file, true, CancellationToken);

		using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);

		fs.Opening = (_, access) =>
		{
			if (access != FileAccess.Read)
				cts.Cancel();
		};

		await new SettingsStorage().Set("value", 2).SerializeInvariantAsync(fs, file, true, cts.Token);

		fs.Opening = null;

		var read = await fs.DeserializeInvariantAsync(file, CancellationToken);

		read.AssertNotNull();
		read.GetValue<int>("value").AssertEqual(2);
	}

	/// <summary>
	/// A read that was cancelled says so instead of answering that the file holds nothing.
	/// </summary>
	[TestMethod]
	public async Task Deserialize_Cancelled_Throws()
	{
		var fs = new HookedFileSystem(new MemoryFileSystem());
		const string file = "/settings.json";

		await new SettingsStorage().Set("value", 1).SerializeAsync(fs, file, true, CancellationToken);

		using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);

		fs.Opening = (_, access) =>
		{
			if (access == FileAccess.Read)
				cts.Cancel();
		};

		var isCancelled = false;

		try
		{
			await file.DeserializeAsync<SettingsStorage>(fs, cts.Token);
		}
		catch (OperationCanceledException)
		{
			isCancelled = true;
		}

		isCancelled.AssertTrue("a cancelled read must not be answered with an empty result");
	}

	/// <summary>
	/// The installed version is the one the installer recorded for the directory the product runs from.
	/// </summary>
	[TestMethod]
	public async Task InstalledVersion_IsWhatTheInstallerRecorded()
	{
		var fs = new MemoryFileSystem();

		fs.CreateDirectory(Paths.InstallerDir);

		await new SettingsStorage()
			.Set("Installations", new[]
			{
				new SettingsStorage()
					.Set("InstallDirectory", Directory.GetCurrentDirectory())
					.Set("Version", "9.8.7"),
			})
			.SerializeInvariantAsync(fs, Paths.InstallerInstallationsConfigPath, true, CancellationToken);

		Paths.ResetInstalledVersionCache();

		try
		{
			(await Paths.GetInstalledVersionAsync(fs, CancellationToken)).AssertEqual("9.8.7");
			(await Paths.GetAppNameWithVersionAsync(fs, CancellationToken)).AssertEqual($"{Paths.AppName} v9.8.7");
		}
		finally
		{
			Paths.ResetInstalledVersionCache();
		}
	}

	[TestMethod]
	public void CompanyPath_IsValid()
	{
		Paths.CompanyPath.AssertNotNull();
		IsNotEmpty(Paths.CompanyPath);
		Path.IsPathRooted(Paths.CompanyPath).AssertTrue();
	}

	[TestMethod]
	public void AppDataPath_IsValid()
	{
		Paths.AppDataPath.AssertNotNull();
		IsNotEmpty(Paths.AppDataPath);
		Path.IsPathRooted(Paths.AppDataPath).AssertTrue();
	}

	[TestMethod]
	public void StorageDir_IsUnderAppDataPath()
	{
		Paths.StorageDir.AssertNotNull();
		Paths.StorageDir.StartsWithIgnoreCase(Paths.AppDataPath).AssertTrue();
	}

	// A language nothing has registered is refused by the setter, and a test host loads only what its own
	// resources carry. Registering an empty translation is enough here: what is under test is the address built
	// for a language, not how any word in it reads. The registry is process-wide, so a code registered here is
	// recorded for the caller to take back out of it.
	private static void UseLanguage(string code, ICollection<string> registered)
	{
		if (!LocalizedStrings.LangCodes.Any(l => l.EqualsIgnoreCase(code)))
		{
			LocalizedStrings.AddLanguage(code, new Dictionary<string, string>());
			registered.Add(code);
		}

		LocalizedStrings.ActiveLanguage = code;

		AreEqual(code, LocalizedStrings.ActiveLanguage);
	}

	[TestMethod]
	[DoNotParallelize]
	public void SiteAddresses_FollowTheLanguage()
	{
		// One test rather than three: the language is global state, and separate tests mutating it race each
		// other into failures that say nothing about the addresses.
		var previous = LocalizedStrings.ActiveLanguage;

		// Setting the active language also puts that language's culture on this thread, and the thread is
		// handed back to the pool for the next test.
		var culture = CultureInfo.CurrentCulture;
		var uiCulture = CultureInfo.CurrentUICulture;

		var registered = new List<string>();

		try
		{
			UseLanguage(LocalizedStrings.RuCode, registered);

			AreEqual("https://stocksharp.com", Paths.GetWebSiteUrl());
			AreEqual("ru", Paths.SiteLanguage);
			IsTrue(Paths.GetPageUrl(Paths.Pages.Store).Contains("/ru/store/"));
			IsTrue(Paths.GetDocUrl("topics/api.html").StartsWith("https://doc.stocksharp.com/"));
			AreEqual("https://doc.stocksharp.com/ru/topics/api", Paths.GetDocUrl("topics/api.html"));
			AreEqual("https://doc.stocksharp.com/ru", Paths.GetDocUrl(string.Empty));
			AreEqual("https://doc.stocksharp.com/en", Paths.GetDocUrl("/en/"));
			AreEqual("https://doc.stocksharp.com/en/topics/api?from=test.html#part", Paths.GetDocUrl("/en/topics/api.html?from=test.html#part"));
			AreEqual("https://doc.stocksharp.com/ru/topics/api/connectors/cex.io", Paths.GetDocUrl("topics/api/connectors/cex.io"));
			AreEqual("https://doc.stocksharp.com/ja/topics/api#step", "https://doc.stocksharp.com/ja/topics/api.html#step".TryBuildDocUrl());
			AreEqual("https://example.test/guide.html", "https://example.test/guide.html".TryBuildDocUrl());
			IsTrue(Paths.Chat.EndsWith("/ru/chat/"));

			// The server stores its topic links with the language already on them, and prefixing those again
			// asks for "/ru/ru/topics/..." - a page that does not exist.
			IsTrue(Paths.GetDocUrl("ru/topics/api.html").EndsWith("/ru/topics/api"));
			IsFalse(Paths.GetDocUrl("ru/topics/api.html").Contains("/ru/ru/"));

			// Files are served from the root whatever one is reading in, and a language in front of one only
			// bounces back to the bare address.
			var file = Paths.GetPageUrl(Paths.Pages.File, 42);

			IsFalse(file.Contains("/ru/"));
			IsTrue(file.Contains("/file/42/"));

			// The applications are translated into more languages than the site is published in; those readers
			// get the English page rather than one that does not exist.
			UseLanguage("cs", registered);

			AreEqual(LocalizedStrings.EnCode, Paths.SiteLanguage);
			IsTrue(Paths.GetPageUrl(Paths.Pages.Store).Contains("/en/store/"));
		}
		finally
		{
			LocalizedStrings.ActiveLanguage = previous;

			foreach (var code in registered)
				LocalizedStrings.RemoveLanguage(code);

			CultureInfo.CurrentCulture = culture;
			CultureInfo.CurrentUICulture = uiCulture;
		}
	}
}
