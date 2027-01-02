namespace StockSharp.Tests;

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;

using StockSharp.Algo.Storages.Csv;

/// <summary>
/// Tests for RemoteStorageClient using mock adapter.
/// </summary>
[TestClass]
public class RemoteStorageClientTests : BaseTestClass
{
	#region Mock Adapter

	private class MockSecurityProvider : ISecurityProvider
	{
		public HashSet<Security> Securities { get; } = [];

		public int Count => Securities.Count;

		public event Action<IEnumerable<Security>> Added { add { } remove { } }
		public event Action<IEnumerable<Security>> Removed { add { } remove { } }
		public event Action Cleared { add { } remove { } }

		public ValueTask<Security> LookupByIdAsync(SecurityId id, CancellationToken cancellationToken)
			=> new(Securities.FirstOrDefault(s => s.ToSecurityId() == id));

		public IAsyncEnumerable<Security> LookupAsync(SecurityLookupMessage criteria)
			=> ToAsyncEnumerable([.. Securities]);

		public ValueTask<SecurityMessage> LookupMessageByIdAsync(SecurityId id, CancellationToken cancellationToken)
		{
			var sec = Securities.FirstOrDefault(s => s.ToSecurityId() == id);
			return new(sec?.ToMessage());
		}

		public IAsyncEnumerable<SecurityMessage> LookupMessagesAsync(SecurityLookupMessage criteria)
			=> ToAsyncEnumerable(Securities.Select(s => s.ToMessage()).ToArray());

		private static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(T[] items, [EnumeratorCancellation] CancellationToken ct = default)
		{
			foreach (var item in items)
			{
				ct.ThrowIfCancellationRequested();
				yield return item;
			}

			await Task.CompletedTask;
		}
	}

	// IMessageAdapterProvider test-double that lets the test capture the exact transport
	// adapter the self-creating RemoteMarketDataDrive ctor obtains from
	// ServicesRegistry.AdapterProvider.CreateTransportAdapter(...). Unlike
	// InMemoryMessageAdapterProvider (which builds a brand-new instance per call and thus
	// cannot be observed), this returns a single pre-created adapter we keep a reference to.
	private sealed class CapturingAdapterProvider(IMessageAdapter transport) : IMessageAdapterProvider
	{
		public IMessageAdapter Transport { get; } = transport ?? throw new ArgumentNullException(nameof(transport));

		IEnumerable<IMessageAdapter> IMessageAdapterProvider.CurrentAdapters => [];
		IEnumerable<IMessageAdapter> IMessageAdapterProvider.PossibleAdapters => [];

		IMessageAdapter IMessageAdapterProvider.CreateTransportAdapter(IdGenerator transactionIdGenerator)
			=> Transport;

		IEnumerable<IMessageAdapter> IMessageAdapterProvider.CreateStockSharpAdapters(IdGenerator transactionIdGenerator, string login, SecureString password)
			=> [];
	}

	#endregion

	#region Constructor Tests

	[TestMethod]
	public void Constructor_ThrowsOnNullAdapter()
	{
		var thrown = false;
		try
		{
			_ = new RemoteStorageClient(null, 100);
		}
		catch (ArgumentNullException)
		{
			thrown = true;
		}
		IsTrue(thrown);
	}

	[TestMethod]
	public void Constructor_ThrowsOnInvalidBatchSize()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var thrown1 = false;
		try
		{
			_ = new RemoteStorageClient(adapter, 0);
		}
		catch (ArgumentOutOfRangeException)
		{
			thrown1 = true;
		}
		IsTrue(thrown1);

		adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		var thrown2 = false;
		try
		{
			_ = new RemoteStorageClient(adapter, -1);
		}
		catch (ArgumentOutOfRangeException)
		{
			thrown2 = true;
		}
		IsTrue(thrown2);
	}

	[TestMethod]
	public void Constructor_CreatesClient()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var client = new RemoteStorageClient(adapter, 100);

		client.AssertNotNull();
	}

	#endregion

	#region VerifyAsync Tests

	[TestMethod]
	[Timeout(5000, CooperativeCancellation = true)]
	public async Task VerifyAsync_ConnectsAndDisconnects()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var client = new RemoteStorageClient(adapter, 100);

		await client.VerifyAsync(CancellationToken);

		IsTrue(adapter.SentMessages.OfType<ConnectMessage>().Any(), "Should send ConnectMessage");
		IsTrue(adapter.SentMessages.OfType<DisconnectMessage>().Any(), "Should send DisconnectMessage after verify");
	}

	#endregion

	#region GetAvailableSecuritiesAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task GetAvailableSecuritiesAsync_ReturnsSecurities()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId1 = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var secId2 = new SecurityId { SecurityCode = "MSFT", BoardCode = "NASDAQ" };

		adapter.SecurityLookupHandler = lookup =>
		{
			var securities = new[]
			{
				new SecurityMessage { SecurityId = secId1 },
				new SecurityMessage { SecurityId = secId2 },
			};
			return (securities, null);
		};

		using var client = new RemoteStorageClient(adapter, 100);

		var result = new List<SecurityId>();
		await foreach (var id in client.GetAvailableSecuritiesAsync())
			result.Add(id);

		HasCount(2, result);
		result.AssertContains(secId1);
		result.AssertContains(secId2);
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task GetAvailableSecuritiesAsync_ReturnsEmpty_WhenNoSecurities()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		adapter.SecurityLookupHandler = lookup =>
		{
			// Return empty array
			return ([], null);
		};

		using var client = new RemoteStorageClient(adapter, 100);

		var result = new List<SecurityId>();
		await foreach (var id in client.GetAvailableSecuritiesAsync())
			result.Add(id);

		HasCount(0, result);
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task GetAvailableSecuritiesAsync_WithArchive_ExtractsSecurities()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		// Create archive using CsvEntityList (same way server does)
		var archive = await CreateSecuritiesArchiveAsync([
			new Security
			{
				Id = "AAPL@NASDAQ",
				Code = "AAPL",
				Name = "Apple Inc",
				Board = ExchangeBoard.Nasdaq,
				Type = SecurityTypes.Stock,
				PriceStep = 0.01m,
				VolumeStep = 1m,
				Decimals = 2,
			},
			new Security
			{
				Id = "MSFT@NASDAQ",
				Code = "MSFT",
				Name = "Microsoft Corp",
				Board = ExchangeBoard.Nasdaq,
				Type = SecurityTypes.Stock,
				PriceStep = 0.01m,
				VolumeStep = 1m,
				Decimals = 2,
			},
		], CancellationToken);

		adapter.SecurityLookupHandler = lookup =>
		{
			// Return empty securities array but with archive in finished message body
			return ([], archive);
		};

		using var client = new RemoteStorageClient(adapter, 100);

		var result = new List<SecurityId>();
		await foreach (var id in client.GetAvailableSecuritiesAsync())
			result.Add(id);

		HasCount(2, result);
		result.AssertContains(new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" });
		result.AssertContains(new SecurityId { SecurityCode = "MSFT", BoardCode = "NASDAQ" });
	}

	private static async Task<byte[]> CreateSecuritiesArchiveAsync(Security[] securities, CancellationToken cancellationToken)
	{
		var fs = Helper.MemorySystem;
		var path = fs.GetSubTemp();

		await using var executor = TimeSpan.FromSeconds(1).CreateExecutorAndRun(_ => { }, cancellationToken);
		await using var registry = new CsvEntityRegistry(fs, path, executor);
		await registry.InitAsync(cancellationToken);

		var securitiesList = (ICsvEntityList)registry.Securities;
		securitiesList.CreateArchivedCopy = true;

		foreach (var security in securities)
			registry.Securities.Save(security);

		// Wait for executor to process
		var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		executor.Add(_ =>
		{
			tcs.TrySetResult();
			return default;
		});
		await tcs.Task.WaitAsync(cancellationToken);

		return await securitiesList.GetCopyAsync(cancellationToken);
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task GetAvailableSecuritiesAsync_WithCorruptedArchive_ThrowsException()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		// Corrupted GZip data (not valid GZip)
		var corruptedArchive = new byte[] { 0x00, 0x01, 0x02, 0x03, 0xFF, 0xFE };

		adapter.SecurityLookupHandler = lookup => ([], corruptedArchive);

		using var client = new RemoteStorageClient(adapter, 100);

		var thrown = false;
		try
		{
			await foreach (var _ in client.GetAvailableSecuritiesAsync()) { }
		}
		catch (InvalidOperationException)
		{
			thrown = true;
		}

		IsTrue(thrown, "Should throw InvalidOperationException for corrupted archive");
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task GetAvailableSecuritiesAsync_WithInvalidCsvInArchive_ThrowsException()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		// Valid GZip but invalid CSV content (not enough columns)
		var invalidCsv = "invalid;csv;data";
		var archive = CreateGZipArchive(invalidCsv);

		adapter.SecurityLookupHandler = lookup => ([], archive);

		using var client = new RemoteStorageClient(adapter, 100);

		var thrown = false;
		try
		{
			await foreach (var _ in client.GetAvailableSecuritiesAsync()) { }
		}
		catch (InvalidOperationException)
		{
			thrown = true;
		}

		IsTrue(thrown, "Should throw InvalidOperationException for invalid CSV in archive");
	}

	private static byte[] CreateGZipArchive(string content)
	{
		var bytes = content.UTF8();
		using var outputStream = new MemoryStream();
		using (var gzipStream = new GZipStream(outputStream, CompressionMode.Compress, leaveOpen: true))
		{
			gzipStream.Write(bytes, 0, bytes.Length);
		}
		return outputStream.ToArray();
	}

	#endregion

	#region GetAvailableDataTypesAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task GetAvailableDataTypesAsync_ReturnsDataTypes()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };

		adapter.DataTypeLookupHandler = lookup =>
		[
			new DataTypeInfoMessage { FileDataType = DataType.Ticks },
			new DataTypeInfoMessage { FileDataType = DataType.Level1 },
			new DataTypeInfoMessage { FileDataType = DataType.MarketDepth },
		];

		using var client = new RemoteStorageClient(adapter, 100);

		var dataTypes = await client.GetAvailableDataTypesAsync(secId, StorageFormats.Binary).ToListAsync(CancellationToken);

		HasCount(3, dataTypes);
		dataTypes.AssertContains(DataType.Ticks);
		dataTypes.AssertContains(DataType.Level1);
		dataTypes.AssertContains(DataType.MarketDepth);
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task GetAvailableDataTypesAsync_ReturnsDeduplicated()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };

		adapter.DataTypeLookupHandler = lookup =>
		[
			new DataTypeInfoMessage { FileDataType = DataType.Ticks },
			new DataTypeInfoMessage { FileDataType = DataType.Ticks }, // duplicate
			new DataTypeInfoMessage { FileDataType = DataType.Level1 },
		];

		using var client = new RemoteStorageClient(adapter, 100);

		var dataTypes = await client.GetAvailableDataTypesAsync(secId, StorageFormats.Binary).ToListAsync(CancellationToken);

		// Deduplicated by content: the duplicated Ticks must collapse into a single Ticks,
		// and Level1 must survive. Asserting the actual elements (not just the count) guards
		// against e.g. dropping Level1 instead of the duplicate.
		HasCount(2, dataTypes);
		dataTypes.AssertContains(DataType.Ticks);
		dataTypes.AssertContains(DataType.Level1);
	}

	#endregion

	#region GetDatesAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task GetDatesAsync_ReturnsDates()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var date1 = new DateTime(2024, 1, 15);
		var date2 = new DateTime(2024, 1, 16);
		var date3 = new DateTime(2024, 1, 17);

		// Feed the dates UNSORTED and with a cross-message duplicate (date2 appears in
		// both messages). This actually exercises the engine's OrderBy().Distinct()
		// (RemoteStorageClient.GetDatesAsync: msgs.SelectMany(i => i.Dates).OrderBy().Distinct()):
		// removing either operator must now make the test fail.
		adapter.DataTypeLookupHandler = lookup =>
		[
			new DataTypeInfoMessage { FileDataType = DataType.Ticks, Dates = [date3, date1] },
			new DataTypeInfoMessage { FileDataType = DataType.Ticks, Dates = [date2, date1] },
		];

		using var client = new RemoteStorageClient(adapter, 100);

		var result = await client.GetDatesAsync(secId, DataType.Ticks, StorageFormats.Binary, CancellationToken);

		var dates = result.ToList();

		// Distinct: date1 was sent twice but must appear once.
		HasCount(3, dates);

		// OrderBy: ascending chronological order regardless of arrival order.
		AreEqual(date1, dates[0]);
		AreEqual(date2, dates[1]);
		AreEqual(date3, dates[2]);
	}

	/// <summary>
	/// A source asks for the dates of every kind of data it downloads at once, over one client.
	/// </summary>
	/// <remarks>
	/// Each request connected the client if it was not connected yet, so the second of two requests made while
	/// the first was still connecting connected it again - which a transport refuses until it is disconnected.
	/// </remarks>
	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task GetDatesAsync_TwoAtOnce_ShareOneConnection()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator()) { ConnectDelay = TimeSpan.FromMilliseconds(200) };

		var secId = new SecurityId { SecurityCode = "GAZP", BoardCode = "TQBR" };
		var date = new DateTime(2025, 4, 1);

		adapter.DataTypeLookupHandler = lookup => [new DataTypeInfoMessage { FileDataType = DataType.Ticks, Dates = [date] }];

		using var client = new RemoteStorageClient(adapter, 100);

		var results = await Task.WhenAll(
			client.GetDatesAsync(secId, DataType.Ticks, StorageFormats.Binary, CancellationToken).AsTask(),
			client.GetDatesAsync(secId, TimeSpan.FromMinutes(1).TimeFrame(), StorageFormats.Binary, CancellationToken).AsTask());

		foreach (var dates in results)
			AreEqual(date, dates.Single());

		AreEqual(1, adapter.SentMessages.Count(m => m.Type == MessageTypes.Connect));
	}

	/// <summary>
	/// A request the server had not answered when the connection was lost is not answered after it comes
	/// back either: a transport that reconnects sends again what is still subscribed, and a request for
	/// what is stored is not that. Its caller is told it failed rather than left waiting for ever.
	/// </summary>
	[TestMethod]
	[Timeout(5000, CooperativeCancellation = true)]
	public async Task GetDatesAsync_WhenTheConnectionIsLost_FailsInsteadOfWaiting()
	{
		// No handler: the lookup is taken and never answered.
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		using var client = new RemoteStorageClient(adapter, 100);

		var asking = client.GetDatesAsync(new SecurityId { SecurityCode = "GAZP", BoardCode = "TQBR" }, DataType.Ticks, StorageFormats.Binary, CancellationToken).AsTask();

		while (!adapter.SentMessages.Any(m => m.Type == MessageTypes.DataTypeLookup))
			await Task.Delay(10, CancellationToken);

		await adapter.SendOutMessageAsync(new ConnectionLostMessage(), CancellationToken);
		await adapter.SendOutMessageAsync(new ConnectionRestoredMessage(), CancellationToken);

		await ThrowsAsync<InvalidOperationException>(() => asking);

		// The client is as good as new for the next request.
		var date = new DateTime(2025, 4, 1);

		adapter.DataTypeLookupHandler = lookup => [new DataTypeInfoMessage { FileDataType = DataType.Ticks, Dates = [date] }];

		AreEqual(date, (await client.GetDatesAsync(new SecurityId { SecurityCode = "GAZP", BoardCode = "TQBR" }, DataType.Ticks, StorageFormats.Binary, CancellationToken)).Single());
	}

	/// <summary>
	/// Requests made at once reach the transport one after another.
	/// </summary>
	/// <remarks>
	/// A transport writes a message as it is handed one, the way a connector hands them over: one at a time.
	/// Handed two at the same moment from two threads, it writes them into each other, and the server can
	/// read neither.
	/// </remarks>
	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task GetDatesAsync_TwoAtOnce_ReachTheTransportOneAfterAnother()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator()) { SendDelay = TimeSpan.FromMilliseconds(100) };

		var secId = new SecurityId { SecurityCode = "GAZP", BoardCode = "TQBR" };
		var date = new DateTime(2025, 4, 1);

		adapter.DataTypeLookupHandler = lookup => [new DataTypeInfoMessage { FileDataType = DataType.Ticks, Dates = [date] }];

		using var client = new RemoteStorageClient(adapter, 100);

		var results = await Task.WhenAll(
			Task.Run(() => client.GetDatesAsync(secId, DataType.Ticks, StorageFormats.Binary, CancellationToken).AsTask(), CancellationToken),
			Task.Run(() => client.GetDatesAsync(secId, TimeSpan.FromMinutes(1).TimeFrame(), StorageFormats.Binary, CancellationToken).AsTask(), CancellationToken));

		foreach (var dates in results)
			AreEqual(date, dates.Single());

		AreEqual(1, adapter.MostSendsAtOnce);
	}

	#endregion

	#region SaveSecuritiesAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task SaveSecuritiesAsync_SendsMessages()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var client = new RemoteStorageClient(adapter, 100);

		var securities = new[]
		{
			new SecurityMessage { SecurityId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" } },
			new SecurityMessage { SecurityId = new SecurityId { SecurityCode = "MSFT", BoardCode = "NASDAQ" } },
		};

		await client.SaveSecuritiesAsync(securities, CancellationToken);

		var sentSecurities = adapter.SentMessages.OfType<SecurityMessage>().ToList();
		HasCount(2, sentSecurities);
	}

	[TestMethod]
	public async Task SaveSecuritiesAsync_ThrowsOnNull()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var client = new RemoteStorageClient(adapter, 100);

		var thrown = false;
		try
		{
			await client.SaveSecuritiesAsync(null, CancellationToken);
		}
		catch (ArgumentNullException)
		{
			thrown = true;
		}
		IsTrue(thrown);
	}

	#endregion

	#region LoadStreamAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task LoadStreamAsync_ReturnsData()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var expectedData = "test data content"u8.ToArray();

		adapter.FileCommandHandler = cmd =>
		{
			if (cmd.Command == CommandTypes.Get)
				return new RemoteFileMessage { Body = expectedData };
			return null;
		};

		using var client = new RemoteStorageClient(adapter, 100);

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var result = await client.LoadStreamAsync(secId, DataType.Ticks, StorageFormats.Binary, new DateTime(2024, 1, 15), CancellationToken);

		result.AssertNotNull();
		AreNotEqual(Stream.Null, result);

		using var ms = new MemoryStream();
		await result.CopyToAsync(ms);
		CollectionAssert.AreEqual(expectedData, ms.ToArray());
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task LoadStreamAsync_ReturnsNullStream_WhenNoData()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		adapter.FileCommandHandler = cmd => null; // No data

		using var client = new RemoteStorageClient(adapter, 100);

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var result = await client.LoadStreamAsync(secId, DataType.Ticks, StorageFormats.Binary, new DateTime(2024, 1, 15), CancellationToken);

		AreEqual(Stream.Null, result);
	}

	#endregion

	#region SaveStreamAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task SaveStreamAsync_SendsCommand()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var client = new RemoteStorageClient(adapter, 100);

		var data = "test data"u8.ToArray();
		using var stream = new MemoryStream(data);

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var date = new DateTime(2024, 1, 15);
		await client.SaveStreamAsync(secId, DataType.Ticks, StorageFormats.Binary, date, stream, CancellationToken);

		var cmd = adapter.SentMessages.OfType<RemoteFileCommandMessage>().First();
		AreEqual(CommandTypes.Update, cmd.Command);
		AreEqual(CommandScopes.File, cmd.Scope);
		AreEqual(secId, cmd.SecurityId);
		AreEqual(DataType.Ticks, cmd.FileDataType);
		AreEqual((int)StorageFormats.Binary, cmd.Format);

		// The actual payload must be carried in Body (the test name claims a command is
		// "sent" - it must carry the bytes we asked to save). Engine: Body = stream.To<byte[]>().
		IsNotNull(cmd.Body);
		CollectionAssert.AreEqual(data, cmd.Body);

		// Engine clamps the day window: From = date, To = date.AddDays(1)
		// (RemoteStorageClient.SaveStreamAsync). Use the same implicit DateTime->DateTimeOffset
		// conversion the engine uses so the comparison is timezone-stable.
		IsTrue(cmd.From.HasValue);
		IsTrue(cmd.To.HasValue);
		AreEqual((DateTimeOffset)date, cmd.From.Value);
		AreEqual((DateTimeOffset)date.AddDays(1), cmd.To.Value);
	}

	[TestMethod]
	public async Task SaveStreamAsync_ThrowsOnNullStream()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var client = new RemoteStorageClient(adapter, 100);

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };

		var thrown = false;
		try
		{
			await client.SaveStreamAsync(secId, DataType.Ticks, StorageFormats.Binary, new DateTime(2024, 1, 15), null, CancellationToken);
		}
		catch (ArgumentNullException)
		{
			thrown = true;
		}
		IsTrue(thrown);
	}

	#endregion

	#region DeleteAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task DeleteAsync_SendsCommand()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var client = new RemoteStorageClient(adapter, 100);

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		await client.DeleteAsync(secId, DataType.Ticks, StorageFormats.Binary, new DateTime(2024, 1, 15), CancellationToken);

		var cmd = adapter.SentMessages.OfType<RemoteFileCommandMessage>().First();
		AreEqual(CommandTypes.Remove, cmd.Command);
		AreEqual(CommandScopes.File, cmd.Scope);
		AreEqual(secId, cmd.SecurityId);
	}

	#endregion

	#region LookupSecuritiesAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task LookupSecuritiesAsync_FiltersExistingSecurities()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var existingId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var newId = new SecurityId { SecurityCode = "MSFT", BoardCode = "NASDAQ" };

		adapter.SecurityLookupHandler = lookup =>
		{
			// Return only the requested securities (based on criteria.SecurityIds)
			var securities = new List<SecurityMessage>();
			foreach (var id in lookup.SecurityIds)
			{
				if (id == existingId)
					securities.Add(new SecurityMessage { SecurityId = existingId });
				else if (id == newId)
					securities.Add(new SecurityMessage { SecurityId = newId });
			}
			return ([.. securities], null);
		};

		var provider = new MockSecurityProvider();
		provider.Securities.Add(new Security { Id = "AAPL@NASDAQ" }); // existing

		using var client = new RemoteStorageClient(adapter, 100);

		// Use criteria with specific security IDs - existing AAPL should be filtered out, only MSFT requested
		var criteria = new SecurityLookupMessage
		{
			SecurityIds = [existingId, newId]
		};

		var result = new List<SecurityMessage>();

		await foreach (var sec in client.LookupSecuritiesAsync(criteria, provider))
			result.Add(sec);

		// Should only return new security, filtering out existing
		HasCount(1, result);
		AreEqual(newId, result[0].SecurityId);
	}

	[TestMethod]
	public async Task LookupSecuritiesAsync_ThrowsOnNullCriteria()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var client = new RemoteStorageClient(adapter, 100);

		var provider = new MockSecurityProvider();

		var thrown = false;
		try
		{
			await foreach (var _ in client.LookupSecuritiesAsync(null, provider)) { }
		}
		catch (ArgumentNullException)
		{
			thrown = true;
		}
		IsTrue(thrown);
	}

	[TestMethod]
	public async Task LookupSecuritiesAsync_ThrowsOnNullProvider()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var client = new RemoteStorageClient(adapter, 100);

		var thrown = false;
		try
		{
			await foreach (var _ in client.LookupSecuritiesAsync(new SecurityLookupMessage(), null)) { }
		}
		catch (ArgumentNullException)
		{
			thrown = true;
		}
		IsTrue(thrown);
	}

	#endregion

	#region LookupBoardsAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task LookupBoardsAsync_ReturnsBoards()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		adapter.BoardLookupHandler = lookup =>
		{
			var boards = new[]
			{
				new BoardMessage { Code = "NASDAQ", ExchangeCode = "NASDAQ" },
				new BoardMessage { Code = "NYSE", ExchangeCode = "NYSE" },
			};
			return (boards, null);
		};

		using var client = new RemoteStorageClient(adapter, 100);

		var result = new List<BoardMessage>();
		await foreach (var board in client.LookupBoardsAsync(new BoardLookupMessage()))
			result.Add(board);

		HasCount(2, result);
		IsTrue(result.Any(b => b.Code == "NASDAQ"));
		IsTrue(result.Any(b => b.Code == "NYSE"));
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task LookupBoardsAsync_WithArchive_ExtractsBoards()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var archive = await CreateBoardsArchiveAsync([
			new ExchangeBoard
			{
				Code = "TBOARD1",
				Exchange = Exchange.Nyse,
				TimeZone = TimeZoneInfo.Utc,
			},
			new ExchangeBoard
			{
				Code = "TBOARD2",
				Exchange = Exchange.Nasdaq,
				TimeZone = TimeZoneInfo.Utc,
			},
		], CancellationToken);

		adapter.BoardLookupHandler = lookup => ([], archive);

		using var client = new RemoteStorageClient(adapter, 100);

		var result = new List<BoardMessage>();
		await foreach (var board in client.LookupBoardsAsync(new BoardLookupMessage()))
			result.Add(board);

		HasCount(2, result);
		IsTrue(result.Any(b => b.Code == "TBOARD1"));
		IsTrue(result.Any(b => b.Code == "TBOARD2"));
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task LookupBoardsAsync_WithCorruptedArchive_ThrowsException()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var corruptedArchive = new byte[] { 0x00, 0x01, 0x02, 0x03, 0xFF, 0xFE };

		adapter.BoardLookupHandler = lookup => ([], corruptedArchive);

		using var client = new RemoteStorageClient(adapter, 100);

		var thrown = false;
		try
		{
			await foreach (var _ in client.LookupBoardsAsync(new BoardLookupMessage())) { }
		}
		catch (InvalidOperationException)
		{
			thrown = true;
		}

		IsTrue(thrown, "Should throw InvalidOperationException for corrupted archive");
	}

	[TestMethod]
	public async Task LookupBoardsAsync_ThrowsOnNullCriteria()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var client = new RemoteStorageClient(adapter, 100);

		var thrown = false;
		try
		{
			await foreach (var _ in client.LookupBoardsAsync(null)) { }
		}
		catch (ArgumentNullException)
		{
			thrown = true;
		}
		IsTrue(thrown);
	}

	private static async Task<byte[]> CreateBoardsArchiveAsync(ExchangeBoard[] boards, CancellationToken cancellationToken)
	{
		var fs = Helper.MemorySystem;
		var path = fs.GetSubTemp();

		await using var executor = TimeSpan.FromSeconds(1).CreateExecutorAndRun(_ => { }, cancellationToken);
		await using var registry = new CsvEntityRegistry(fs, path, executor);
		await registry.InitAsync(cancellationToken);

		var boardsList = (ICsvEntityList)registry.ExchangeBoards;
		boardsList.CreateArchivedCopy = true;

		foreach (var board in boards)
			registry.ExchangeBoards.Add(board);

		// Wait for executor to process
		var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		executor.Add(_ =>
		{
			tcs.TrySetResult();
			return default;
		});
		await tcs.Task.WaitAsync(cancellationToken);

		return await boardsList.GetCopyAsync(cancellationToken);
	}

	#endregion

	#region Dispose Tests

	[TestMethod]
	public void Dispose_DoesNotDisposeExternallyOwnedAdapter()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		var client = new RemoteStorageClient(adapter, 100);

		// Sanity: nothing is disposed before the call.
		IsFalse(adapter.IsDisposed);
		IsFalse(client.IsDisposed);

		client.Dispose();

		// The client wraps the supplied adapter in a SubscriptionMessageAdapter without
		// OwnInnerAdapter = true (RemoteStorageClient ctor). Per the wrapper contract
		// (IMessageAdapterWrapper.Dispose: "if (OwnInnerAdapter) InnerAdapter.Dispose()"),
		// an externally supplied adapter is caller-owned and must NOT be disposed by the
		// client - the caller keeps ownership. IsDisposed IS public (DisposableBase), so we
		// assert that contract directly instead of merely "no exception".
		IsTrue(client.IsDisposed);
		IsFalse(adapter.IsDisposed, "externally supplied adapter must remain caller-owned and not be disposed by the client");
	}

	#endregion

	#region RemoteMarketDataDrive Tests

	private RemoteMarketDataDrive CreateDrive(MockRemoteAdapter adapter = null)
	{
		adapter ??= new MockRemoteAdapter(new IncrementalIdGenerator());
		return new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);
	}

	#region RemoteMarketDataDrive Constructor Tests

	[TestMethod]
	public void Drive_Constructor_WithAddress_UsesGivenAddress()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);

		AreEqual(RemoteMarketDataDrive.DefaultAddress, drive.Address);
	}

	[TestMethod]
	public void Drive_Constructor_Default_UsesDefaultAddress()
	{
		// The genuine parameterless constructor: it must default Address to DefaultAddress.
		// The transport adapter factory (ServicesRegistry.AdapterProvider) is lazy and only
		// resolves when Client is first touched - the test harness registers
		// InMemoryMessageAdapterProvider(typeof(MockRemoteAdapter)) (see AsmInit), so disposing
		// the drive (which lazily creates the client) stays self-contained.
		using var drive = new RemoteMarketDataDrive();

		AreEqual(RemoteMarketDataDrive.DefaultAddress, drive.Address);
		AreEqual(RemoteMarketDataDrive.DefaultTargetCompId, drive.TargetCompId);
	}

	[TestMethod]
	public void Drive_Constructor_WithAdapter_ThrowsOnNull()
	{
		var thrown = false;
		try
		{
			_ = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, (IMessageAdapter)null);
		}
		catch (ArgumentNullException)
		{
			thrown = true;
		}
		IsTrue(thrown);
	}

	#endregion

	#region RemoteMarketDataDrive Property Tests

	[TestMethod]
	public void Drive_Address_GetSet_Works()
	{
		using var drive = CreateDrive();

		var newAddress = "192.168.1.1:8080".To<System.Net.EndPoint>();
		drive.Address = newAddress;

		AreEqual(newAddress, drive.Address);
	}

	[TestMethod]
	public void Drive_Address_ThrowsOnNull()
	{
		using var drive = CreateDrive();

		var thrown = false;
		try
		{
			drive.Address = null;
		}
		catch (ArgumentNullException)
		{
			thrown = true;
		}
		IsTrue(thrown);
	}

	[TestMethod]
	public void Drive_Path_GetSet_ConvertsToAddress()
	{
		using var drive = CreateDrive();

		drive.Path = "10.0.0.1:9000";

		AreEqual("10.0.0.1:9000", drive.Path);
		AreEqual("10.0.0.1:9000".To<System.Net.EndPoint>(), drive.Address);
	}

	[TestMethod]
	public void Drive_Path_ThrowsOnEmpty()
	{
		using var drive = CreateDrive();

		var thrown = false;
		try
		{
			drive.Path = "";
		}
		catch (ArgumentNullException)
		{
			thrown = true;
		}
		IsTrue(thrown);
	}

	[TestMethod]
	public void Drive_TargetCompId_GetSet_Works()
	{
		using var drive = CreateDrive();

		AreEqual(RemoteMarketDataDrive.DefaultTargetCompId, drive.TargetCompId);

		drive.TargetCompId = "CustomTarget";
		AreEqual("CustomTarget", drive.TargetCompId);
	}

	[TestMethod]
	public void Drive_TargetCompId_ThrowsOnEmpty()
	{
		using var drive = CreateDrive();

		var thrown = false;
		try
		{
			drive.TargetCompId = "";
		}
		catch (ArgumentNullException)
		{
			thrown = true;
		}
		IsTrue(thrown);
	}

	[TestMethod]
	public void Drive_SecurityBatchSize_GetSet_Works()
	{
		using var drive = CreateDrive();

		AreEqual(1000, drive.SecurityBatchSize); // default

		drive.SecurityBatchSize = 500;
		AreEqual(500, drive.SecurityBatchSize);
	}

	[TestMethod]
	public void Drive_SecurityBatchSize_ThrowsOnZeroOrNegative()
	{
		using var drive = CreateDrive();

		var thrown1 = false;
		try
		{
			drive.SecurityBatchSize = 0;
		}
		catch (ArgumentOutOfRangeException)
		{
			thrown1 = true;
		}
		IsTrue(thrown1);

		var thrown2 = false;
		try
		{
			drive.SecurityBatchSize = -1;
		}
		catch (ArgumentOutOfRangeException)
		{
			thrown2 = true;
		}
		IsTrue(thrown2);
	}

	[TestMethod]
	public void Drive_Timeout_GetSet_Works()
	{
		using var drive = CreateDrive();

		AreEqual(TimeSpan.FromMinutes(2), drive.Timeout); // default

		drive.Timeout = TimeSpan.FromSeconds(30);
		AreEqual(TimeSpan.FromSeconds(30), drive.Timeout);
	}

	[TestMethod]
	public void Drive_Timeout_ThrowsOnZeroOrNegative()
	{
		using var drive = CreateDrive();

		var thrown1 = false;
		try
		{
			drive.Timeout = TimeSpan.Zero;
		}
		catch (ArgumentOutOfRangeException)
		{
			thrown1 = true;
		}
		IsTrue(thrown1);

		var thrown2 = false;
		try
		{
			drive.Timeout = TimeSpan.FromSeconds(-1);
		}
		catch (ArgumentOutOfRangeException)
		{
			thrown2 = true;
		}
		IsTrue(thrown2);
	}

	[TestMethod]
	public void Drive_Credentials_NotNull()
	{
		using var drive = CreateDrive();

		drive.Credentials.AssertNotNull();
	}

	#endregion

	#region RemoteMarketDataDrive GetStorageDrive Tests

	[TestMethod]
	public void Drive_GetStorageDrive_ReturnsStorageDrive()
	{
		using var drive = CreateDrive();

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var storageDrive = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);

		storageDrive.AssertNotNull();
		AreEqual(drive, storageDrive.Drive);
	}

	[TestMethod]
	public void Drive_GetStorageDrive_ReturnsSameInstanceForSameParams()
	{
		using var drive = CreateDrive();

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };

		var storageDrive1 = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);
		var storageDrive2 = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);

		AreSame(storageDrive1, storageDrive2);
	}

	[TestMethod]
	public void Drive_GetStorageDrive_ReturnsDifferentInstanceForDifferentParams()
	{
		using var drive = CreateDrive();

		var secId1 = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var secId2 = new SecurityId { SecurityCode = "MSFT", BoardCode = "NASDAQ" };

		var storageDrive1 = drive.GetStorageDrive(secId1, DataType.Ticks, StorageFormats.Binary);
		var storageDrive2 = drive.GetStorageDrive(secId2, DataType.Ticks, StorageFormats.Binary);

		AreNotSame(storageDrive1, storageDrive2);
	}

	[TestMethod]
	public void Drive_GetStorageDrive_ThrowsOnNullDataType()
	{
		using var drive = CreateDrive();

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };

		var thrown = false;
		try
		{
			drive.GetStorageDrive(secId, null, StorageFormats.Binary);
		}
		catch (ArgumentNullException)
		{
			thrown = true;
		}
		IsTrue(thrown);
	}

	#endregion

	#region RemoteMarketDataDrive GetAvailableSecuritiesAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task Drive_GetAvailableSecuritiesAsync_ReturnsSecurities()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId1 = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var secId2 = new SecurityId { SecurityCode = "MSFT", BoardCode = "NASDAQ" };

		adapter.SecurityLookupHandler = lookup =>
		{
			var securities = new[]
			{
				new SecurityMessage { SecurityId = secId1 },
				new SecurityMessage { SecurityId = secId2 },
			};
			return (securities, null);
		};

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);

		var result = new List<SecurityId>();
		await foreach (var id in drive.GetAvailableSecuritiesAsync())
			result.Add(id);

		HasCount(2, result);
		result.AssertContains(secId1);
		result.AssertContains(secId2);
	}

	#endregion

	#region RemoteMarketDataDrive GetAvailableDataTypesAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task Drive_GetAvailableDataTypesAsync_ReturnsDataTypes()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };

		adapter.DataTypeLookupHandler = lookup =>
		[
			new DataTypeInfoMessage { FileDataType = DataType.Ticks },
			new DataTypeInfoMessage { FileDataType = DataType.Level1 },
		];

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);

		var dataTypes = await drive.GetAvailableDataTypesAsync(secId, StorageFormats.Binary).ToListAsync(CancellationToken);

		HasCount(2, dataTypes);
		dataTypes.AssertContains(DataType.Ticks);
		dataTypes.AssertContains(DataType.Level1);
	}

	#endregion

	#region RemoteMarketDataDrive VerifyAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task Drive_VerifyAsync_ConnectsSuccessfully()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);

		// Should not throw
		await drive.VerifyAsync(CancellationToken);

		IsTrue(adapter.SentMessages.OfType<ConnectMessage>().Any());
	}

	#endregion

	#region RemoteMarketDataDrive LookupSecuritiesAsync Tests

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task Drive_LookupSecuritiesAsync_ReturnsSecurities()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };

		adapter.SecurityLookupHandler = lookup =>
		{
			return ([new SecurityMessage { SecurityId = secId, Name = "Apple Inc" }], null);
		};

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);

		var criteria = new SecurityLookupMessage();
		var provider = new MockSecurityProvider();

		var result = new List<SecurityMessage>();
		await foreach (var sec in drive.LookupSecuritiesAsync(criteria, provider))
			result.Add(sec);

		HasCount(1, result);
		AreEqual(secId, result[0].SecurityId);
	}

	#endregion

	#region RemoteMarketDataDrive Save/Load Tests

	[TestMethod]
	public async Task Drive_SaveLoad_PreservesSettings()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);

		// Set custom values
		drive.TargetCompId = "CustomTarget";
		drive.SecurityBatchSize = 500;
		drive.Timeout = TimeSpan.FromSeconds(45);
		drive.Credentials.Email = "test@example.com";
		drive.Credentials.Password = "secret".To<SecureString>();

		// Save
		var storage = new SettingsStorage();
		await drive.SaveAsync(storage, CancellationToken);

		// Create new drive and load
		var adapter2 = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var drive2 = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter2);
		await drive2.LoadAsync(storage, CancellationToken);

		// Verify
		AreEqual("CustomTarget", drive2.TargetCompId);
		AreEqual(500, drive2.SecurityBatchSize);
		AreEqual(TimeSpan.FromSeconds(45), drive2.Timeout);
		AreEqual("test@example.com", drive2.Credentials.Email);
	}

	#endregion

	#region RemoteStorageDrive Tests (via GetStorageDrive)

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task StorageDrive_GetDatesAsync_ReturnsDates()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var date1 = new DateTime(2024, 1, 15);
		var date2 = new DateTime(2024, 1, 16);

		adapter.DataTypeLookupHandler = lookup =>
		[
			new DataTypeInfoMessage { FileDataType = DataType.Ticks, Dates = [date1, date2] },
		];

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);
		var storageDrive = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);

		var datesList = await storageDrive.GetDatesAsync().ToListAsync(CancellationToken);

		HasCount(2, datesList);
		AreEqual(date1, datesList[0]);
		AreEqual(date2, datesList[1]);
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task StorageDrive_GetDatesAsync_CachesResults()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var callCount = 0;

		adapter.DataTypeLookupHandler = lookup =>
		{
			callCount++;
			return [new DataTypeInfoMessage { FileDataType = DataType.Ticks, Dates = [new DateTime(2024, 1, 15)] }];
		};

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);
		var storageDrive = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);

		// First call
		await storageDrive.GetDatesAsync().ToListAsync(CancellationToken);

		// Second call within cache time (3 seconds)
		await storageDrive.GetDatesAsync().ToListAsync(CancellationToken);

		// Should only call adapter once due to caching
		AreEqual(1, callCount);
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task StorageDrive_LoadStreamAsync_ReturnsData()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var expectedData = "test market data"u8.ToArray();
		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };

		adapter.FileCommandHandler = cmd =>
		{
			if (cmd.Command == CommandTypes.Get)
				return new RemoteFileMessage { Body = expectedData };
			return null;
		};

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);
		var storageDrive = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);

		var result = await storageDrive.LoadStreamAsync(new DateTime(2024, 1, 15), true, CancellationToken);

		result.AssertNotNull();
		AreNotEqual(Stream.Null, result);

		using var ms = new MemoryStream();
		await result.CopyToAsync(ms);
		CollectionAssert.AreEqual(expectedData, ms.ToArray());
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task StorageDrive_SaveStreamAsync_SendsData()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var data = "test data to save"u8.ToArray();

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);
		var storageDrive = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);

		var date = new DateTime(2024, 1, 15);
		using var stream = new MemoryStream(data);
		await storageDrive.SaveStreamAsync(date, stream, CancellationToken);

		var cmd = adapter.SentMessages.OfType<RemoteFileCommandMessage>().First();
		AreEqual(CommandTypes.Update, cmd.Command);
		AreEqual(secId, cmd.SecurityId);
		AreEqual(DataType.Ticks, cmd.FileDataType);

		// "SendsData" must actually carry the saved bytes through to the command Body,
		// otherwise the name is unproven.
		IsNotNull(cmd.Body);
		CollectionAssert.AreEqual(data, cmd.Body);

		// Day-bounded window passed through from the storage drive to the client.
		IsTrue(cmd.From.HasValue);
		IsTrue(cmd.To.HasValue);
		AreEqual((DateTimeOffset)date, cmd.From.Value);
		AreEqual((DateTimeOffset)date.AddDays(1), cmd.To.Value);
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task StorageDrive_DeleteAsync_SendsCommand()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);
		var storageDrive = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);

		await storageDrive.DeleteAsync(new DateTime(2024, 1, 15), CancellationToken);

		var cmd = adapter.SentMessages.OfType<RemoteFileCommandMessage>().First();
		AreEqual(CommandTypes.Remove, cmd.Command);
		AreEqual(secId, cmd.SecurityId);
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task StorageDrive_ClearDatesCacheAsync_InvalidatesCache()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var callCount = 0;

		adapter.DataTypeLookupHandler = lookup =>
		{
			callCount++;
			return [new DataTypeInfoMessage { FileDataType = DataType.Ticks, Dates = [new DateTime(2024, 1, 15)] }];
		};

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);
		var storageDrive = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);

		// Populate the 3-second dates cache.
		await storageDrive.GetDatesAsync().ToListAsync(CancellationToken);
		AreEqual(1, callCount);

		// Explicitly clear the cache. The IMarketDataDrive contract for clearing the dates
		// cache means "drop the cached availability info", so the very next GetDatesAsync
		// must hit the adapter again even though we are still inside the 3s TTL window.
		await storageDrive.ClearDatesCacheAsync(CancellationToken);

		// Within the TTL but after an explicit clear -> must re-query the adapter.
		await storageDrive.GetDatesAsync().ToListAsync(CancellationToken);
		AreEqual(2, callCount, "ClearDatesCacheAsync must invalidate the cached dates so the next GetDatesAsync re-queries the adapter");
	}

	// A server whose day list follows the file commands it was actually sent, so a day that appears or
	// disappears in a reply is the server's own state rather than the test's bookkeeping.
	private static void ServeDatesFromFileCommands(MockRemoteAdapter adapter, params DateTime[] initial)
	{
		adapter.DataTypeLookupHandler = lookup =>
		{
			var dates = new HashSet<DateTime>(initial);

			foreach (var cmd in adapter.SentMessages.OfType<RemoteFileCommandMessage>())
			{
				if (cmd.From is not DateTime from)
					continue;

				if (cmd.Command == CommandTypes.Update)
					dates.Add(from.Date);
				else if (cmd.Command == CommandTypes.Remove)
					dates.Remove(from.Date);
			}

			return [new DataTypeInfoMessage { FileDataType = DataType.Ticks, Dates = [.. dates.OrderBy(d => d)] }];
		};
	}

	// The days themselves, so a day that is missing or left over is visible in the failure.
	private static string Days(IEnumerable<DateTime> dates)
		=> dates.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).JoinComma();

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task StorageDrive_SaveStreamAsync_SavedDayIsInTheDatesRightAway()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var day1 = new DateTime(2024, 1, 15);
		var day2 = new DateTime(2024, 1, 16);

		ServeDatesFromFileCommands(adapter, day1);

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);
		var storageDrive = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);

		// Reading the days first is what fills the 3s cache, which is the state a writer finds the
		// drive in whenever it checked what was there before deciding to write.
		AreEqual("2024-01-15", Days(await storageDrive.GetDatesAsync().ToArrayAsync(CancellationToken)));

		using var stream = new MemoryStream("day two"u8.ToArray());
		await storageDrive.SaveStreamAsync(day2, stream, CancellationToken);

		// What this same drive was told to save is part of what it reports: the local drive adds the
		// day to its own list on save, and a caller reads these days to decide whether a day still has
		// to be written.
		AreEqual("2024-01-15,2024-01-16", Days(await storageDrive.GetDatesAsync().ToArrayAsync(CancellationToken)), "a day saved through the drive is in the days it reports");
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task StorageDrive_DeleteAsync_DeletedDayIsOutOfTheDatesRightAway()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var day1 = new DateTime(2024, 1, 15);
		var day2 = new DateTime(2024, 1, 16);

		ServeDatesFromFileCommands(adapter, day1, day2);

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);
		var storageDrive = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);

		AreEqual("2024-01-15,2024-01-16", Days(await storageDrive.GetDatesAsync().ToArrayAsync(CancellationToken)));

		await storageDrive.DeleteAsync(day2, CancellationToken);

		// The other half of the same promise: a day this drive was told to delete is gone from what it
		// reports, or a caller goes on to load a day it just removed.
		AreEqual("2024-01-15", Days(await storageDrive.GetDatesAsync().ToArrayAsync(CancellationToken)), "a day deleted through the drive is out of the days it reports");
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	public async Task StorageDrive_ClearDatesCacheAsync_DuringEnumeration_TheReaderStillGetsTheRest()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());

		var secId = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var day1 = new DateTime(2024, 1, 15);
		var day2 = new DateTime(2024, 1, 16);

		ServeDatesFromFileCommands(adapter, day1, day2);

		using var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);
		var storageDrive = drive.GetStorageDrive(secId, DataType.Ticks, StorageFormats.Binary);

		var enumerator = storageDrive.GetDatesAsync().GetAsyncEnumerator(CancellationToken);

		try
		{
			IsTrue(await enumerator.MoveNextAsync());
			AreEqual(day1, enumerator.Current);

			// Cleared while a reader is half way through the days. The reader keeps the list it started
			// on and finishes it, instead of failing on a cache dropped underneath it.
			await storageDrive.ClearDatesCacheAsync(CancellationToken);

			IsTrue(await enumerator.MoveNextAsync(), "an enumeration that began before the cache was cleared still delivers the rest of its days");
			AreEqual(day2, enumerator.Current);
			IsFalse(await enumerator.MoveNextAsync());
		}
		finally
		{
			await enumerator.DisposeAsync();
		}
	}

	#endregion

	[TestMethod]
	[Timeout(15000, CooperativeCancellation = true)]
	public async Task Drive_ReconfiguringAnOpenDriveChangesTheSessionAndDropsCachedDates()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		var id = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		ServeDatesFromFileCommands(adapter, new DateTime(2024, 1, 15));

		using var drive = CreateDrive(adapter);
		drive.Credentials.Email = "catalog";
		var storage = drive.GetStorageDrive(id, DataType.Ticks, StorageFormats.Binary);
		AreEqual("2024-01-15", Days(await storage.GetDatesAsync().ToArrayAsync(CancellationToken)));
		AreEqual("catalog", adapter.Login);

		using var edited = CreateDrive();
		edited.Credentials.Email = "reader";
		edited.TargetCompId = "History";
		await drive.ApplyAsync(edited, CancellationToken);
		ServeDatesFromFileCommands(adapter, new DateTime(2024, 1, 17));
		var dates = await storage.GetDatesAsync().ToArrayAsync(CancellationToken);

		AreEqual("reader", adapter.Login);
		AreEqual("reader", adapter.SenderCompId);
		AreEqual("History", adapter.TargetCompId);
		AreEqual("2024-01-17", Days(dates));
		AreEqual(2, adapter.SentMessages.Count(m => m.Type == MessageTypes.Connect));
		IsFalse(adapter.IsDisposed);
	}

	[TestMethod]
	[Timeout(15000, CooperativeCancellation = true)]
	public async Task Drive_DirectlyEditingCredentialsInvalidatesDatesBeforeTheNextRead()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var drive = CreateDrive(adapter);
		var id = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var storage = drive.GetStorageDrive(id, DataType.Ticks, StorageFormats.Binary);
		drive.Credentials.Email = "catalog";
		ServeDatesFromFileCommands(adapter, new DateTime(2024, 1, 15));
		AreEqual("2024-01-15", Days(await storage.GetDatesAsync().ToArrayAsync(CancellationToken)));

		drive.Credentials.Email = "reader";
		drive.TargetCompId = "History";
		ServeDatesFromFileCommands(adapter, new DateTime(2024, 1, 19));
		AreEqual("2024-01-19", Days(await storage.GetDatesAsync().ToArrayAsync(CancellationToken)));
		AreEqual("reader", adapter.Login);
		AreEqual("History", adapter.TargetCompId);
		AreEqual(2, adapter.SentMessages.Count(m => m.Type == MessageTypes.Connect));

		await drive.VerifyAsync(CancellationToken);
		ServeDatesFromFileCommands(adapter, new DateTime(2024, 1, 20));
		AreEqual("2024-01-20", Days(await storage.GetDatesAsync().ToArrayAsync(CancellationToken)));
	}

	[TestMethod]
	[Timeout(15000, CooperativeCancellation = true)]
	public async Task Drive_VerificationAfterChangingTheAccountUsesTheNewIdentity()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var drive = CreateDrive(adapter);
		drive.Credentials.Email = "catalog";
		await drive.VerifyAsync(CancellationToken);
		AreEqual("catalog", adapter.Login);

		// Verification disconnected. A new verification must check the credentials now displayed.
		drive.Credentials.Email = "reader";
		await drive.VerifyAsync(CancellationToken);
		AreEqual(2, adapter.SentMessages.Count(m => m.Type == MessageTypes.Connect));
		AreEqual("reader", adapter.Login);
		AreEqual("reader", adapter.SenderCompId);
	}

	[TestMethod]
	[Timeout(15000, CooperativeCancellation = true)]
	public async Task Drive_CancellingReconfigurationAtDisconnectAllowsReadingAgain()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		using var drive = CreateDrive(adapter);
		var id = new SecurityId { SecurityCode = "AAPL", BoardCode = "NASDAQ" };
		var storage = drive.GetStorageDrive(id, DataType.Ticks, StorageFormats.Binary);
		ServeDatesFromFileCommands(adapter, new DateTime(2024, 1, 15));
		AreEqual("2024-01-15", Days(await storage.GetDatesAsync().ToArrayAsync(CancellationToken)));

		using var edited = CreateDrive();
		edited.Credentials.Email = "reader";
		using var stop = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
		ValueTask CancelAtDisconnect(Message message, CancellationToken token)
		{
			if (message is DisconnectMessage)
				stop.Cancel();
			return default;
		}

		adapter.NewOutMessageAsync += CancelAtDisconnect;
		try
		{
			await drive.ApplyAsync(edited, stop.Token);
		}
		catch (OperationCanceledException) when (stop.IsCancellationRequested)
		{
			// A cancellation can win before the new profile is applied.
		}
		finally
		{
			adapter.NewOutMessageAsync -= CancelAtDisconnect;
		}

		IsTrue(stop.IsCancellationRequested);
		await storage.ClearDatesCacheAsync(CancellationToken);
		ServeDatesFromFileCommands(adapter, new DateTime(2024, 1, 17));
		using var read = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
		read.CancelAfter(TimeSpan.FromSeconds(3));
		try
		{
			AreEqual("2024-01-17", Days(await storage.GetDatesAsync().ToArrayAsync(read.Token)));
		}
		catch (OperationCanceledException) when (!CancellationToken.IsCancellationRequested && read.IsCancellationRequested)
		{
			Fail($"Reading dates stalled after cancellation. Messages: {string.Join(", ", adapter.SentMessages.Select(m => m.Type))}.");
		}
		AreEqual(2, adapter.SentMessages.Count(m => m.Type == MessageTypes.Connect));
	}

	#region RemoteMarketDataDrive Dispose Tests

	[TestMethod]
	public void Drive_Dispose_CanBeCalledMultipleTimes()
	{
		var adapter = new MockRemoteAdapter(new IncrementalIdGenerator());
		var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress, adapter);

		// Should not throw on multiple dispose calls
		drive.Dispose();
		drive.Dispose();
	}

	[TestMethod]
	[Timeout(10000, CooperativeCancellation = true)]
	[DoNotParallelize] // The registered IMessageAdapterProvider is process-wide, and sibling tests read it.
	public async Task Drive_Dispose_DisposesSelfCreatedTransportAdapter()
	{
		// Bug #1: the self-creating ctor (RemoteMarketDataDrive(EndPoint)) builds its own
		// transport adapter via ServicesRegistry.AdapterProvider.CreateTransportAdapter(...).
		// That adapter is owned by the drive (nobody else holds it), yet DisposeManaged only
		// disposes Client. Client wraps the adapter in a SubscriptionMessageAdapter with
		// OwnInnerAdapter = false, so the wrapper does NOT cascade Dispose to the inner
		// transport adapter -> the self-created adapter leaks.
		//
		// Legitimate seam (no private-field reflection): ServicesRegistry.AdapterProvider is
		// ConfigManager.GetService<IMessageAdapterProvider>(), which is settable. We register a
		// provider returning an instrumented adapter we keep a reference to, drive the
		// self-creating ctor, force the lazy adapter/Client to materialize, dispose the drive,
		// and assert the captured adapter was disposed.
		var captured = new MockRemoteAdapter(new IncrementalIdGenerator());

		// Preserve and restore the harness-registered provider so the rest of the suite
		// (e.g. Drive_Constructor_Default_UsesDefaultAddress) keeps seeing MockRemoteAdapter.
		var previous = ConfigManager.GetService<IMessageAdapterProvider>();
		ConfigManager.RegisterService<IMessageAdapterProvider>(new CapturingAdapterProvider(captured));

		try
		{
			var drive = new RemoteMarketDataDrive(RemoteMarketDataDrive.DefaultAddress);

			// Force the Lazy<IMessageAdapter> (and thus Client) to materialize through the
			// registered provider, so the captured adapter is actually the one in use.
			// VerifyAsync is answered by the mock (Connect/Disconnect) and is bounded.
			await drive.VerifyAsync(CancellationToken);

			IsFalse(captured.IsDisposed, "sanity: the self-created transport adapter must not be disposed before drive disposal");

			drive.Dispose();

			// Canonical contract: an owned, self-created transport adapter MUST be disposed by
			// the drive. On the current engine it is NOT (leak) -> this assertion goes RED.
			IsTrue(captured.IsDisposed, "the self-created transport adapter must be disposed when the drive is disposed");
		}
		finally
		{
			ConfigManager.RegisterService(previous);
		}
	}

	#endregion

	#endregion
}

class MockRemoteAdapter : MessageAdapter,
	IAddressAdapter<System.Net.EndPoint>,
	ISenderTargetAdapter,
	ILoginPasswordAdapter
{
	public ConcurrentQueue<Message> SentMessages { get; } = [];
	public Dictionary<long, ISubscriptionMessage> ActiveSubscriptions { get; } = [];

	public Func<SecurityLookupMessage, (SecurityMessage[] securities, byte[] archive)> SecurityLookupHandler { get; set; }
	public Func<BoardLookupMessage, (BoardMessage[] boards, byte[] archive)> BoardLookupHandler { get; set; }
	public Func<DataTypeLookupMessage, DataTypeInfoMessage[]> DataTypeLookupHandler { get; set; }
	public Func<RemoteFileCommandMessage, RemoteFileMessage> FileCommandHandler { get; set; }
	public bool SimulateTimeout { get; set; }

	/// <summary>
	/// How long connecting takes, during which a second connect is refused as a transport refuses it.
	/// </summary>
	public TimeSpan ConnectDelay { get; set; }

	private int _connections;

	/// <summary>
	/// How long the transport takes to write a message, during which it must not be handed another.
	/// </summary>
	public TimeSpan SendDelay { get; set; }

	/// <summary>
	/// The most messages the transport was ever writing at one moment.
	/// </summary>
	public int MostSendsAtOnce => Volatile.Read(ref _mostSends);

	private int _sends;
	private int _mostSends;

	// IAddressAdapter<EndPoint>
	public System.Net.EndPoint Address { get; set; }

	// ISenderTargetAdapter
	public string SenderCompId { get; set; }
	public string TargetCompId { get; set; }

	// ILoginPasswordAdapter
	public string Login { get; set; }
	public SecureString Password { get; set; }

	public MockRemoteAdapter(IdGenerator transactionIdGenerator)
		: base(transactionIdGenerator)
	{
		this.AddMarketDataSupport();
		this.AddTransactionalSupport();

		this.AddSupportedMarketDataType(DataType.Securities);
		this.AddSupportedMarketDataType(DataType.Level1);
	}

	public override async ValueTask SendInMessageAsync(Message message, CancellationToken cancellationToken)
	{
		var sends = Interlocked.Increment(ref _sends);

		for (var most = Volatile.Read(ref _mostSends); sends > most; most = Volatile.Read(ref _mostSends))
			Interlocked.CompareExchange(ref _mostSends, sends, most);

		try
		{
			if (SendDelay > TimeSpan.Zero)
				await Task.Delay(SendDelay, cancellationToken);

			await base.SendInMessageAsync(message, cancellationToken);
		}
		finally
		{
			Interlocked.Decrement(ref _sends);
		}
	}

	protected override async ValueTask OnSendInMessageAsync(Message message, CancellationToken cancellationToken)
	{
		SentMessages.Enqueue(message);

		switch (message.Type)
		{
			case MessageTypes.Connect:
				if (Interlocked.Increment(ref _connections) > 1)
					throw new InvalidOperationException("Connected again without disconnecting.");

				if (ConnectDelay > TimeSpan.Zero)
					await Task.Delay(ConnectDelay, cancellationToken);

				if (!SimulateTimeout)
					await SendOutMessageAsync(new ConnectMessage(), cancellationToken);
				break;

			case MessageTypes.Disconnect:
				Interlocked.Exchange(ref _connections, 0);
				await SendOutMessageAsync(new DisconnectMessage(), cancellationToken);
				break;

			case MessageTypes.SecurityLookup:
			{
				var lookup = (SecurityLookupMessage)message;
				var isSubscribe = ((ISubscriptionMessage)lookup).IsSubscribe;

				if (isSubscribe)
				{
					ActiveSubscriptions[lookup.TransactionId] = lookup;

					// Send subscription response
					await SendOutMessageAsync(lookup.CreateResponse(), cancellationToken);

					if (SecurityLookupHandler != null && !SimulateTimeout)
					{
						var (securities, archive) = SecurityLookupHandler(lookup);

						foreach (var sec in securities)
						{
							sec.OriginalTransactionId = lookup.TransactionId;
							await SendOutMessageAsync(sec, cancellationToken);
						}

						// Send finished message with optional archive
						var finished = new SubscriptionFinishedMessage { OriginalTransactionId = lookup.TransactionId };

						if (archive != null && archive.Length > 0)
							finished.Body = archive;

						await SendOutMessageAsync(finished, cancellationToken);
					}
				}
				else
				{
					ActiveSubscriptions.Remove(lookup.OriginalTransactionId);
					await SendOutMessageAsync(lookup.CreateResponse(), cancellationToken);
				}
				break;
			}

			case MessageTypes.DataTypeLookup:
			{
				var lookup = (DataTypeLookupMessage)message;
				var isSubscribe = ((ISubscriptionMessage)lookup).IsSubscribe;

				if (isSubscribe)
				{
					ActiveSubscriptions[lookup.TransactionId] = lookup;

					// Send subscription response
					await SendOutMessageAsync(lookup.CreateResponse(), cancellationToken);

					if (DataTypeLookupHandler != null && !SimulateTimeout)
					{
						var results = DataTypeLookupHandler(lookup);

						foreach (var info in results)
						{
							info.OriginalTransactionId = lookup.TransactionId;
							await SendOutMessageAsync(info, cancellationToken);
						}

						await SendOutMessageAsync(new SubscriptionFinishedMessage { OriginalTransactionId = lookup.TransactionId }, cancellationToken);
					}
				}
				break;
			}

			case MessageTypes.RemoteFileCommand:
			{
				var cmd = (RemoteFileCommandMessage)message;

				if (cmd.Command == CommandTypes.Get)
				{
					ActiveSubscriptions[cmd.TransactionId] = cmd;
					await SendOutMessageAsync(cmd.CreateResponse(), cancellationToken);

					if (FileCommandHandler != null && !SimulateTimeout)
					{
						var result = FileCommandHandler(cmd);

						if (result != null)
						{
							result.OriginalTransactionId = cmd.TransactionId;
							await SendOutMessageAsync(result, cancellationToken);
						}

						await SendOutMessageAsync(new SubscriptionFinishedMessage { OriginalTransactionId = cmd.TransactionId }, cancellationToken);
					}
				}
				break;
			}

			case MessageTypes.BoardLookup:
			{
				var lookup = (BoardLookupMessage)message;
				var isSubscribe = ((ISubscriptionMessage)lookup).IsSubscribe;

				if (isSubscribe)
				{
					ActiveSubscriptions[lookup.TransactionId] = lookup;

					await SendOutMessageAsync(lookup.CreateResponse(), cancellationToken);

					if (BoardLookupHandler != null && !SimulateTimeout)
					{
						var (boards, archive) = BoardLookupHandler(lookup);

						foreach (var board in boards)
						{
							board.OriginalTransactionId = lookup.TransactionId;
							await SendOutMessageAsync(board, cancellationToken);
						}

						var finished = new SubscriptionFinishedMessage { OriginalTransactionId = lookup.TransactionId };

						if (archive != null && archive.Length > 0)
							finished.Body = archive;

						await SendOutMessageAsync(finished, cancellationToken);
					}
				}
				else
				{
					ActiveSubscriptions.Remove(lookup.OriginalTransactionId);
					await SendOutMessageAsync(lookup.CreateResponse(), cancellationToken);
				}
				break;
			}
		}
	}
}
