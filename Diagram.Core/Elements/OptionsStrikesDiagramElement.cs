namespace StockSharp.Diagram.Elements;

/// <summary>
/// Filtering derivatives by underlying asset diagram element.
/// </summary>
[Display(
	ResourceType = typeof(LocalizedStrings),
	Name = LocalizedStrings.StrikesKey,
	Description = LocalizedStrings.OptionsStrikesDiagramElementKey,
	GroupName = LocalizedStrings.OptionsKey
)]
[Doc("topics/designer/strategies/using_visual_designer/elements/options/strikes.html")]
public class OptionsStrikesDiagramElement : DiagramElement
{
	private readonly DiagramSocket _outputSocket;

	private DiagramSocketValue _pendingAsset;
	private IMarketDataProvider _priceSource;
	private readonly Dictionary<SecurityId, Security[]> _derivatives = [];

	/// <inheritdoc />
	public override Guid TypeId { get; } = "7B62274F-AD0C-4EF6-812A-C6D9CA733AFD".To<Guid>();

	/// <inheritdoc />
	public override string IconName { get; } = "Filter";

	private readonly DiagramElementParam<OptionTypes?> _optionType;

	/// <summary>
	/// Option type.
	/// </summary>
	public OptionTypes? OptionType
	{
		get => _optionType.Value;
		set => _optionType.Value = value;
	}

	private readonly DiagramElementParam<DateTime?> _expirationDate;

	/// <summary>
	/// Expiration date.
	/// </summary>
	public DateTime? ExpirationDate
	{
		get => _expirationDate.Value;
		set => _expirationDate.Value = value;
	}

	private readonly DiagramElementParam<int?> _leftOffset;

	/// <summary>
	/// Left offset.
	/// </summary>
	public int? LeftOffset
	{
		get => _leftOffset.Value;
		set => _leftOffset.Value = value;
	}

	private readonly DiagramElementParam<int?> _rightOffset;

	/// <summary>
	/// Right offset.
	/// </summary>
	public int? RightOffset
	{
		get => _rightOffset.Value;
		set => _rightOffset.Value = value;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="OptionsStrikesDiagramElement"/>.
	/// </summary>
	public OptionsStrikesDiagramElement()
	{
		AddInput(StaticSocketIds.UnderlyingAsset, LocalizedStrings.UnderlyingAsset, DiagramSocketType.Security, ProcessUnderlyingAsset);

		_outputSocket = AddOutput(StaticSocketIds.Options, LocalizedStrings.Options, DiagramSocketType.Options);

		_optionType = AddParam<OptionTypes?>(nameof(OptionType), null)
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Options, LocalizedStrings.OptionType, LocalizedStrings.OptionType + ".", 10);

		_expirationDate = AddParam<DateTime?>(nameof(ExpirationDate), null)
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Options, LocalizedStrings.ExpiryDate, LocalizedStrings.ExpiryDate + ".", 20);

		_leftOffset = AddParam<int?>(nameof(LeftOffset), null)
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Options, LocalizedStrings.Strike + " (<-)", LocalizedStrings.StrikeLeftOffset, 30);

		_rightOffset = AddParam<int?>(nameof(RightOffset), null)
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Options, LocalizedStrings.Strike + " (->)", LocalizedStrings.StrikeRightOffset, 40);
	}

	private void ProcessUnderlyingAsset(DiagramSocketValue value)
	{
		StopWaitingForPrice();

		if (value.GetValue<Security>() is not { } asset)
			return;

		if (LeftOffset is null && RightOffset is null)
		{
			PublishOptions(asset, value, value.Time, null);
			return;
		}

		var provider = Strategy.SafeGetConnector();
		if (asset.GetCurrentPrice(provider) is decimal price)
		{
			PublishOptions(asset, value, value.Time, price);
			return;
		}

		_pendingAsset = value;
		_priceSource = provider;
		provider.ValuesChanged += OnMarketDataChanged;
	}

	private void OnMarketDataChanged(Security security, IEnumerable<KeyValuePair<Level1Fields, object>> changes, DateTime serverTime, DateTime localTime)
	{
		if (_pendingAsset is not { Value: Security asset } pending || _priceSource is not { } provider ||
			security.ToSecurityId() != asset.ToSecurityId() ||
			!changes.Any(change => change.Key == Level1Fields.LastTradePrice) ||
			asset.GetCurrentPrice(provider) is not decimal price)
			return;

		StopWaitingForPrice();
		PublishOptions(asset, pending, serverTime, price);
		Strategy.Flush(serverTime);
	}

	private void StopWaitingForPrice()
	{
		if (_priceSource is { } provider)
			provider.ValuesChanged -= OnMarketDataChanged;

		_priceSource = null;
		_pendingAsset = null;
	}

	private void PublishOptions(Security asset, DiagramSocketValue source, DateTime time, decimal? price)
	{
		if (!_derivatives.TryGetValue(asset.ToSecurityId(), out var derivatives))
			throw new InvalidOperationException(LocalizedStrings.SecurityNoFound.Put(asset.Id));

		var optionType = OptionType;
		var options = derivatives.Where(option => option.Strike is not null && (optionType is null || option.OptionType == optionType)).ToArray();
		if (options.Length == 0)
			return;

		if (price is decimal assetPrice)
		{
			if (options.GetCentralStrike(assetPrice)?.Strike is not decimal centralStrike)
				return;

			options = [.. options.FilterByStrikes(centralStrike, LeftOffset, RightOffset)];
		}

		RaiseProcessOutput(_outputSocket, time, options, source);
	}

	/// <inheritdoc/>
	protected override async ValueTask OnPrepareAsync(CancellationToken cancellationToken)
	{
		await base.OnPrepareAsync(cancellationToken);

		_derivatives.Clear();

		var expirationDate = ExpirationDate;

		foreach (var asset in Strategy.StartSecurities)
		{
			_derivatives[asset.ToSecurityId()] = await asset
				.GetDerivativesAsync(Strategy, expirationDate)
				.ToArrayAsync(cancellationToken);
		}
	}

	/// <inheritdoc/>
	protected override void OnStop()
	{
		StopWaitingForPrice();
		base.OnStop();
	}

	/// <inheritdoc/>
	protected override void OnReseted()
	{
		base.OnReseted();

		StopWaitingForPrice();
	}
}
