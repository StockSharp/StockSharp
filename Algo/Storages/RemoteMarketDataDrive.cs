namespace StockSharp.Algo.Storages;

using System.Net;
using System.Security;

/// <summary>
/// Remote storage of market data working via <see cref="RemoteStorageClient"/>.
/// </summary>
public class RemoteMarketDataDrive : BaseMarketDataDrive
{
	private class RemoteStorageDrive : IMarketDataStorageDrive
	{
		private readonly RemoteMarketDataDrive _parent;
		private readonly SecurityId _securityId;
		private readonly DataType _dataType;
		private readonly StorageFormats _format;

		public RemoteStorageDrive(RemoteMarketDataDrive parent, SecurityId securityId, DataType dataType, StorageFormats format)
		{
			if (securityId == default)
				throw new ArgumentNullException(nameof(securityId));

			if (dataType == null)
				throw new ArgumentNullException(nameof(dataType));

			_parent = parent ?? throw new ArgumentNullException(nameof(parent));
			_securityId = securityId;
			_dataType = dataType ?? throw new ArgumentNullException(nameof(dataType));
			_format = format;
		}

		IMarketDataDrive IMarketDataStorageDrive.Drive => _parent;

		private static readonly TimeSpan _datesCachePeriod = TimeSpan.FromSeconds(3);

		private readonly Lock _datesSync = new();
		private RemoteStorageClient _datesClient;
		private DateTime[] _dates;
		private DateTime _prevDatesSync;

		// Each change replaces the array rather than editing it, so a reader half way through the days
		// finishes the list it started on.
		private DateTime[] TryGetCachedDates(RemoteStorageClient client)
		{
			using (_datesSync.EnterScope())
				return _datesClient == client && _dates is not null && (DateTime.UtcNow - _prevDatesSync) <= _datesCachePeriod ? _dates : null;
		}

		private DateTime[] SetDates(RemoteStorageClient client, DateTime[] dates)
		{
			using (_datesSync.EnterScope())
			{
				_datesClient = client;
				_dates = dates;
				_prevDatesSync = DateTime.UtcNow;

				return dates;
			}
		}

		private void ChangeDate(RemoteStorageClient client, DateTime date, bool remove)
		{
			date = date.UtcKind();

			using (_datesSync.EnterScope())
			{
				if (_datesClient != client || _dates is null)
					return;

				if (remove)
					_dates = [.. _dates.Where(d => d != date)];
				else if (!_dates.Contains(date))
					_dates = [.. _dates.Append(date).OrderBy(d => d)];
			}
		}

		IAsyncEnumerable<DateTime> IMarketDataStorageDrive.GetDatesAsync()
		{
			return Impl();

			async IAsyncEnumerable<DateTime> Impl([EnumeratorCancellation] CancellationToken cancellationToken = default)
			{
				var client = await _parent.GetClientAsync(cancellationToken);
				var dates = TryGetCachedDates(client)
					?? SetDates(client, [.. await client.GetDatesAsync(_securityId, _dataType, _format, cancellationToken)]);

				foreach (var date in dates)
				{
					cancellationToken.ThrowIfCancellationRequested();
					yield return date;
				}
			}
		}

		ValueTask IMarketDataStorageDrive.ClearDatesCacheAsync(CancellationToken cancellationToken)
		{
			using (_datesSync.EnterScope())
			{
				_datesClient = null;
				_dates = null;
				_prevDatesSync = default;
			}

			return default;
		}

		async ValueTask IMarketDataStorageDrive.DeleteAsync(DateTime date, CancellationToken cancellationToken)
		{
			var client = await _parent.GetClientAsync(cancellationToken);
			await client.DeleteAsync(_securityId, _dataType, _format, date, cancellationToken);

			// A caller reads these days to decide what still has to be written, so a day this drive
			// removed is out of them at once rather than after the cache expires.
			ChangeDate(client, date, true);
		}

		async ValueTask IMarketDataStorageDrive.SaveStreamAsync(DateTime date, Stream stream, CancellationToken cancellationToken)
		{
			var client = await _parent.GetClientAsync(cancellationToken);
			await client.SaveStreamAsync(_securityId, _dataType, _format, date, stream, cancellationToken);

			ChangeDate(client, date, false);
		}

		async ValueTask<Stream> IMarketDataStorageDrive.LoadStreamAsync(DateTime date, bool readOnly, CancellationToken cancellationToken)
		{
			var client = await _parent.GetClientAsync(cancellationToken);
			return await client.LoadStreamAsync(_securityId, _dataType, _format, date, cancellationToken);
		}
	}

	private readonly SynchronizedDictionary<(SecurityId, DataType, StorageFormats), RemoteStorageDrive> _remoteStorages = [];

	/// <summary>
	/// Default value for <see cref="Address"/>.
	/// </summary>
	public static readonly EndPoint DefaultAddress = "127.0.0.1:5002".To<EndPoint>();

	/// <summary>
	/// Default value for <see cref="TargetCompId"/>.
	/// </summary>
	public static readonly string DefaultTargetCompId = "StockSharpHydraMD";

	private readonly Lazy<IMessageAdapter> _adapter;
	private readonly bool _ownAdapter;

	/// <summary>
	/// Initializes a new instance of the <see cref="RemoteMarketDataDrive"/>.
	/// </summary>
	public RemoteMarketDataDrive()
		: this(DefaultAddress)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="RemoteMarketDataDrive"/>.
	/// </summary>
	/// <param name="address">Server address.</param>
	public RemoteMarketDataDrive(EndPoint address)
		: this(address, () => ServicesRegistry.AdapterProvider.CreateTransportAdapter(new IncrementalIdGenerator()), true)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="RemoteMarketDataDrive"/>.
	/// </summary>
	/// <param name="address">Server address.</param>
	/// <param name="adapter">Message adapter.</param>
	public RemoteMarketDataDrive(EndPoint address, IMessageAdapter adapter)
		: this(address, adapter is null ? throw new ArgumentNullException(nameof(adapter)) : () => adapter, false)
	{
	}

	private RemoteMarketDataDrive(EndPoint address, Func<IMessageAdapter> adapterFactory, bool ownAdapter)
	{
		_adapter = new(adapterFactory ?? throw new ArgumentNullException(nameof(adapterFactory)));
		_ownAdapter = ownAdapter;
		Address = address ?? throw new ArgumentNullException(nameof(address));
	}

	/// <inheritdoc />
	protected override void DisposeManaged()
	{
		_client?.Dispose();

		if (_ownAdapter && _adapter.IsValueCreated)
			_adapter.Value.Dispose();

		base.DisposeManaged();
	}

	private readonly record struct Profile(EndPoint Address, string Target, string Login, SecureString Password, int BatchSize);

	private Profile CurrentProfile => new(Address, TargetCompId, Credentials.Email.IsEmpty("stocksharp"), Credentials.Password, SecurityBatchSize);

	private readonly AsyncLock _clientSync = new();
	private RemoteStorageClient _client;
	private Profile _profile;

	private async ValueTask<RemoteStorageClient> GetClientAsync(CancellationToken cancellationToken)
	{
		// Serialize changes to the transport, not independent data requests.
		using (await _clientSync.LockAsync(cancellationToken))
		{
			var profile = CurrentProfile;
			if (_client != null && _profile != profile)
				await CloseClientAsync(cancellationToken);

			_profile = profile;
			return _client ??= CreateClient(profile);
		}
	}

	private async ValueTask CloseClientAsync(CancellationToken cancellationToken)
	{
		if (_client is not { } client)
			return;

		// Once disconnected this wrapper must never be reused, even if loading the new settings is cancelled.
		_client = null;
		_profile = default;
		using (client)
			await client.DisconnectAsync(cancellationToken);
	}

	/// <summary>
	/// Information about the login and password for access to remote storage.
	/// </summary>
	public ServerCredentials Credentials { get; } = new();

	private EndPoint _address = DefaultAddress;

	/// <summary>
	/// Server address.
	/// </summary>
	public EndPoint Address
	{
		get => _address;
		set => _address = value ?? throw new ArgumentNullException(nameof(value));
	}

	private string _targetCompId = DefaultTargetCompId;

	/// <summary>
	/// Target ID.
	/// </summary>
	public string TargetCompId
	{
		get => _targetCompId;
		set
		{
			if (value.IsEmpty())
				throw new ArgumentNullException(nameof(value));

			_targetCompId = value;
		}
	}

	private int _securityBatchSize = 1000;

	/// <summary>
	/// The new instruments request block size. By default it does not exceed 1000 elements.
	/// </summary>
	public int SecurityBatchSize
	{
		get => _securityBatchSize;
		set
		{
			if (value <= 0)
				throw new ArgumentOutOfRangeException(nameof(value), value, LocalizedStrings.InvalidValue);

			_securityBatchSize = value;
		}
	}

	private TimeSpan _timeout = TimeSpan.FromMinutes(2);

	/// <summary>
	/// Timeout
	/// </summary>
	public TimeSpan Timeout
	{
		get => _timeout;
		set
		{
			if (value <= TimeSpan.Zero)
				throw new ArgumentOutOfRangeException(nameof(value), value, LocalizedStrings.InvalidValue);

			_timeout = value;
		}
	}

	/// <summary>
	/// Logs.
	/// </summary>
	public ILogSource Logs { get; set; }

	/// <inheritdoc />
	public override string Path
	{
		get => Address.To<string>();
		set
		{
			if (value.IsEmpty())
				throw new ArgumentNullException(nameof(value));

			Address = value.To<EndPoint>();
		}
	}

	private RemoteStorageClient CreateClient(Profile profile)
	{
		var adapter = _adapter.Value;

		if (adapter is IAddressAdapter<EndPoint> addressAdapter)
			addressAdapter.Address = profile.Address;

		if (adapter is ISenderTargetAdapter sta)
		{
			sta.SenderCompId = profile.Login;
			sta.TargetCompId = profile.Target;
		}

		if (adapter is ILoginPasswordAdapter la)
		{
			la.Login = profile.Login;
			la.Password = profile.Password;
		}

		adapter.Parent ??= Logs ?? ServicesRegistry.LogManager?.Application;

		return new(adapter, profile.BatchSize);
	}

	private async IAsyncEnumerable<T> ReadAsync<T>(Func<RemoteStorageClient, IAsyncEnumerable<T>> read,
		[EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		var client = await GetClientAsync(cancellationToken);
		await foreach (var item in read(client).WithCancellation(cancellationToken))
			yield return item;
	}

	/// <inheritdoc />
	public override IAsyncEnumerable<SecurityId> GetAvailableSecuritiesAsync()
		=> ReadAsync(client => client.GetAvailableSecuritiesAsync());

	/// <inheritdoc />
	public override IAsyncEnumerable<DataType> GetAvailableDataTypesAsync(SecurityId securityId, StorageFormats format)
		=> ReadAsync(client => client.GetAvailableDataTypesAsync(securityId, format));

	/// <inheritdoc />
	public override IMarketDataStorageDrive GetStorageDrive(SecurityId securityId, DataType dataType, StorageFormats format)
	{
		if (dataType is null)
			throw new ArgumentNullException(nameof(dataType));

		return _remoteStorages.SafeAdd((securityId, dataType, format),
			key => new(this, securityId, dataType, format));
	}

	/// <inheritdoc />
	public override async ValueTask VerifyAsync(CancellationToken cancellationToken)
	{
		using (await _clientSync.LockAsync(cancellationToken))
		{
			await CloseClientAsync(cancellationToken);
			using var probe = CreateClient(CurrentProfile);
			await probe.VerifyAsync(cancellationToken);
		}
	}

	/// <inheritdoc />
	public override IAsyncEnumerable<SecurityMessage> LookupSecuritiesAsync(SecurityLookupMessage criteria, ISecurityProvider securityProvider)
		=> ReadAsync(client => client.LookupSecuritiesAsync(criteria, securityProvider));

	/// <inheritdoc />
	public override async Task LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		using (await _clientSync.LockAsync(cancellationToken))
		{
			await CloseClientAsync(cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();

			await base.LoadAsync(storage, cancellationToken);
			await Credentials.LoadAsync(storage, nameof(Credentials), cancellationToken);
			TargetCompId = storage.GetValue(nameof(TargetCompId), TargetCompId);
			SecurityBatchSize = storage.GetValue(nameof(SecurityBatchSize), SecurityBatchSize);
			Timeout = storage.GetValue(nameof(Timeout), Timeout);
		}
	}

	/// <inheritdoc />
	public override async Task SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.SaveAsync(storage, cancellationToken);

		storage
			.Set(nameof(Credentials), await Credentials.SaveAsync(cancellationToken))
			.Set(nameof(TargetCompId), TargetCompId)
			.Set(nameof(SecurityBatchSize), SecurityBatchSize)
			.Set(nameof(Timeout), Timeout);
		;
	}
}
