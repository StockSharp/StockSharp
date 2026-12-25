namespace StockSharp.Diagram;

/// <summary>
/// The strategy whose algorithm is presented in the form of a diagram.
/// </summary>
public class DiagramStrategy : Strategy, INotifyPropertiesChanged
{
	private readonly List<(IDiagramElementParam Parameter, bool IgnoreOnSave)> _customParameters = [];
	private readonly HashSet<IStrategyParam> _diagramParam = [];

	private CompositionDiagramElement _composition;
	private SettingsStorage _compositionSettings;
	private Security[] _startSecurities = [];

	/// <summary>
	/// The strategy diagram. Settings loaded before a diagram was set are applied by
	/// <see cref="SetCompositionAsync"/>, or at the start of the strategy.
	/// </summary>
	[Browsable(false)]
	public CompositionDiagramElement Composition
	{
		get => _composition;
		set
		{
			var prev = _composition;

			if (prev == value)
				return;

			if (prev is not null)
				DisposeComposition(prev);

			_composition = value;

			if (value is not null)
				CreateComposition(value);
		}
	}

	/// <summary>
	/// Set <see cref="Composition"/> and apply to it the settings loaded before it was set.
	/// </summary>
	/// <param name="composition">The strategy diagram.</param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	/// <returns><see cref="ValueTask"/></returns>
	public async ValueTask SetCompositionAsync(CompositionDiagramElement composition, CancellationToken cancellationToken)
	{
		Composition = composition;

		if (composition is not null)
			await ApplyPendingCompositionSettingsAsync(composition, cancellationToken);
	}

	// The elements run inside handlers of the connector, which cannot wait for the stop.
	internal void RequestStopByElement(Exception error)
		=> RequestStop(error);

	// A failed input is reported without changing the strategy's normal error and stop policy.
	internal void ReportElementError(Exception error)
		=> OnError(error);

	private readonly StrategyParam<int> _overflowLimit;

	/// <summary>
	/// Max allowed elements per iteration to prevent stack overflow.
	/// </summary>
	[Display(
		ResourceType = typeof(LocalizedStrings),
		GroupName = LocalizedStrings.SettingsKey,
		Name = LocalizedStrings.OverflowKey,
		Description = LocalizedStrings.OverflowLimitKey,
		Order = 301)]
	public int OverflowLimit
	{
		get => _overflowLimit.Value;
		set => _overflowLimit.Value = value;
	}

	/// <inheritdoc/>
	protected override TimeSpan? HistoryCalculated
	{
		get
		{
			static T? getMaxOrNull<T>(IEnumerable<T?> values)
				where T : struct, IComparable<T>
			{
				if (values is null)
					throw new ArgumentNullException(nameof(values));

				T max = default;

				foreach (var v in values)
				{
					if (v is null)
						return null;

					if (v.Value.CompareTo(max) > 0)
						max = v.Value;
				}

				return max;
			}

			var composition = Composition;

			var maxTf = getMaxOrNull(composition.FindAllElements<CandlesDiagramElement>().Select(e => e.DataType.Arg as TimeSpan?));
			if (maxTf is null)
				return null;

			var maxNumValuesToInitialize = composition.FindAllElements<IndicatorDiagramElement>().Select(e => e.Indicator?.NumValuesToInitialize ?? 0).Concat([1]).Max();

			var interval = maxTf.Value.Multiply(maxNumValuesToInitialize);

			return TimeSpan.FromDays(interval.TotalDays.Ceiling());
		}
	}

	/// <summary>
	/// The strategy diagram change event.
	/// </summary>
	public event Action<CompositionDiagramElement> CompositionChanged;

	/// <summary>
	/// Initializes a new instance of the <see cref="DiagramStrategy"/>.
	/// </summary>
	public DiagramStrategy()
	{
		_overflowLimit = Param(nameof(OverflowLimit), 100)
			.SetDisplay(LocalizedStrings.Overflow, LocalizedStrings.OverflowLimit, LocalizedStrings.Schema)
			.SetRange(1, int.MaxValue)
			.SetBasic(false);

		_overflowLimit.CanOptimize = false;
	}

	private static IEnumerable<IDiagramElementParam> GetOptimizedParams(CompositionDiagramElement composition)
		=> composition.Parameters.Where(p => p.CanOptimize && p.Type.CanOptimize());

	private class IgnoreRefresh { }

	private void RefreshParameters(CompositionDiagramElement composition)
	{
		if (Scope<IgnoreRefresh>.IsDefined)
			return;

		var toRemove = _diagramParam.ToHashSet();

		foreach (var p in GetOptimizedParams(composition))
		{
			try
			{
				if (!Parameters.TryGetValue(p.Name, out var sp))
				{
					sp = StrategyParamHelper.CreateParam(p.Type, p.Name);
					sp.Attributes.AddRange(p.Attributes);
					sp.Value = p.Value;

					_diagramParam.Add(sp);
					Parameters.Add(sp);
				}
				else
				{
					sp.Attributes.Clear();
					sp.Attributes.AddRange(p.Attributes);
					sp.Value = p.Value;
					toRemove.Remove(sp);
				}
			}
			catch (Exception ex)
			{
				LogError(ex);
			}
		}

		foreach (var p in toRemove)
		{
			_diagramParam.Remove(p);
			Parameters.Remove(p);
		}
	}

	private void CreateComposition(CompositionDiagramElement composition)
	{
		if (composition is null)
			throw new ArgumentNullException(nameof(composition));

		composition.Changed += OnCompositionChanged;
		composition.PropertiesChanged += RaisePropertiesChanged;

		composition.CanAutoName = false;
		composition.Strategy = this;

		composition.Init(this);

		RefreshParameters(composition);

		CompositionChanged?.Invoke(composition);
	}

	private void DisposeComposition(CompositionDiagramElement composition)
	{
		if (composition is null)
			throw new ArgumentNullException(nameof(composition));

		composition.UnInit();
		composition.Parent = null;
		composition.Changed -= OnCompositionChanged;
		composition.PropertiesChanged -= RaisePropertiesChanged;
	}

	private void OnCompositionChanged()
	{
		var composition = Composition;
		if (composition is not null)
			RefreshParameters(composition);

		RaiseParametersChanged(nameof(Composition));
		RaisePropertiesChanged();
	}

	/// <inheritdoc />
	protected override async ValueTask OnStartedAsync(DateTime time, CancellationToken cancellationToken)
	{
		await base.OnStartedAsync(time, cancellationToken);

		var composition = Composition ?? throw new InvalidOperationException(LocalizedStrings.DiagramNotSet);

		await ApplyPendingCompositionSettingsAsync(composition, cancellationToken);

		if (composition.HasErrors)
			throw new InvalidOperationException(LocalizedStrings.DiagramContainsErrors);

		composition.SuspendUndoManager();

		using (new Scope<IgnoreRefresh>())
		{
			try
			{
				TrySetParameters(composition);
			}
			catch
			{
				TryResetParameters();
				throw;
			}

			// A value can reshape its element, and the composition then gathers the parameters it shows anew.
			foreach (var param in GetOptimizedParams(composition).ToArray())
			{
				if (!Parameters.TryGetValue(param.Name, out var sParam) ||
					sParam.Value is null)
					continue;

				try
				{
					param.Value = sParam.Value;
				}
				catch (Exception ex)
				{
					LogError(ex);
				}
			}
		}

		_startSecurities = await GetStartSecuritiesAsync(composition, cancellationToken);

		await composition.PrepareAsync(cancellationToken);
	}

	/// <summary>
	/// Securities the diagram refers to at the start: <see cref="Strategy.Security"/> and the security values
	/// of the elements' parameters, resolved through the security provider. Available to the elements
	/// from <see cref="DiagramElement.PrepareAsync"/>.
	/// </summary>
	internal IReadOnlyList<Security> StartSecurities => _startSecurities;

	private async ValueTask<Security[]> GetStartSecuritiesAsync(CompositionDiagramElement composition, CancellationToken cancellationToken)
	{
		var found = new Dictionary<SecurityId, Security>();

		void add(Security security)
		{
			if (security is not null && !security.IsAllSecurity())
				found.TryAdd(security.ToSecurityId(), security);
		}

		void walk(CompositionDiagramElement parent)
		{
			foreach (var element in parent.Elements)
			{
				foreach (var param in element.Parameters)
				{
					switch (param.Value)
					{
						case Security security:
							add(security);
							break;
						case IEnumerable<Security> securities:
							securities.ForEach(add);
							break;
					}
				}

				if (element is CompositionDiagramElement child)
					walk(child);
			}
		}

		add(Security);
		walk(composition);

		var result = new List<Security>(found.Count);

		foreach (var (id, security) in found)
			result.Add(await this.LookupByIdAsync(id, cancellationToken) ?? security);

		return [.. result];
	}

	/// <inheritdoc />
	protected override void OnStarted2(DateTime time)
	{
		var composition = Composition ?? throw new InvalidOperationException(LocalizedStrings.DiagramNotSet);

		base.OnStarted2(time);

		this.SuspendRules(() =>
		{
			try
			{
				composition.Start(time);
			}
			catch (Exception)
			{
				StopComposition(composition);
				throw;
			}
		});
	}

	/// <inheritdoc />
	protected override void OnStopped()
	{
		var composition = Composition;

		if (composition is not null)
			StopComposition(composition);

		ClearElementsState();
		ClearSocketsState();

		base.OnStopped();
	}

	private void TrySetParameters(CompositionDiagramElement composition)
	{
		ArgumentNullException.ThrowIfNull(composition);

		// Assigning a value can rebuild the list of exposed parameters.
		var inputs = composition.Parameters
			.Where(p => p.Type == typeof(Security) || p.Type == typeof(Portfolio))
			.ToArray();

		foreach (var p in inputs)
		{
			if (p.Value is not null)
				continue;

			object value = p.Type == typeof(Security) ? GetSecurity() : GetPortfolio();
			_customParameters.Add((p, p.IgnoreOnSave));
			p.SetValueWithIgnoreOnSave(value);
		}
	}

	private void TryResetParameters()
	{
		foreach (var (param, ignoreOnSave) in _customParameters.CopyAndClear())
		{
			param.Value = null;
			param.IgnoreOnSave = ignoreOnSave;
		}
	}

	private void StopComposition(CompositionDiagramElement composition)
	{
		if (composition is null)
			throw new ArgumentNullException(nameof(composition));

		composition.Stop();
		TryResetParameters();

		Composition.ResumeUndoManager();
	}

	/// <summary>
	/// Flush non trigger (root) elements.
	/// </summary>
	public void Flush<TMessage>(TMessage message)
		where TMessage : IServerTimeMessage
	{
		Flush(message.ServerTime);
	}

	/// <summary>
	/// Flush non trigger (root) elements.
	/// </summary>
	public void Flush(DateTime time)
	{
		Composition.Flush(time);

		ClearElementsState();
		ClearSocketsState();
	}

	private void ClearSocketsState()
	{
		foreach (var socket in _changedSockets)
		{
			socket.Value = null;
		}

		_changedSockets.Clear();
	}

	private void ClearElementsState()
	{
		foreach (var element in _changedElements)
		{
			element.ClearSocketValues();
		}

		_changedElements.Clear();
	}

	private readonly HashSet<DiagramElement> _changedElements = [];
	private readonly HashSet<DiagramSocket> _changedSockets = [];

	internal void ClearStateRequired(DiagramElement element, bool need)
	{
		if (element == null)
			throw new ArgumentNullException(nameof(element));

		if (need)
			_changedElements.Add(element);
		else
			_changedElements.Remove(element);
	}

	internal void ClearStateRequired(DiagramSocket socket, bool need)
	{
		if (socket == null)
			throw new ArgumentNullException(nameof(socket));

		if (need)
			_changedSockets.Add(socket);
		else
			_changedSockets.Remove(socket);
	}

	/// <inheritdoc />
	protected override void OnReseted()
	{
		var composition = Composition;

		if (composition != null && !composition.HasErrors)
			composition.Reset();

		_startSecurities = [];

		base.OnReseted();
	}

	private const string _compositionKey = "CompositionSettings";

	/// <inheritdoc />
	public override async Task SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.SaveAsync(storage, cancellationToken);

		// Settings still waiting to be applied are what the strategy was given, so they are what it saves.
		if (_compositionSettings != null)
			storage.SetValue(_compositionKey, _compositionSettings);
		else if (Composition is { } composition)
			storage.SetValue(_compositionKey, await composition.SaveAsync(cancellationToken));
	}

	// The field carries settings across the gap where no composition exists. Once a composition
	// has taken them it holds them itself, and a copy left behind here would outlive the truth.
	private async ValueTask ApplyPendingCompositionSettingsAsync(CompositionDiagramElement composition, CancellationToken cancellationToken)
	{
		var settings = _compositionSettings;

		if (settings is null)
			return;

		_compositionSettings = null;
		await composition.LoadAsync(settings, cancellationToken);
	}

	/// <inheritdoc />
	public override async Task LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		if (Composition is null)
		{
			// Settings can arrive before a composition does, so they wait here and are applied at the start.
			if (storage.ContainsKey(_compositionKey))
				_compositionSettings = storage.GetValue<SettingsStorage>(_compositionKey);
		}
		else if (storage.GetValue<SettingsStorage>(_compositionKey) is { } compositionSettings)
		{
			// what is loaded now replaces settings that were still waiting for the start
			_compositionSettings = null;
			await Composition.LoadAsync(compositionSettings, cancellationToken);
		}

		await base.LoadAsync(storage, cancellationToken);
	}

	/// <inheritdoc />
	protected override async ValueTask CopyToAsync(Strategy copy, CancellationToken cancellationToken)
	{
		await base.CopyToAsync(copy, cancellationToken);

		var diagramCopy = (DiagramStrategy)copy;
		diagramCopy._compositionSettings = _compositionSettings;
		diagramCopy.Composition = Composition is null ? null : (CompositionDiagramElement)await Composition.CloneAsync(true, cancellationToken);
	}

	#region INotifyPropertiesChanged

	/// <summary>
	/// The available properties change event.
	/// </summary>
	public event Action PropertiesChanged;

	/// <summary>
	/// To call the available properties change event.
	/// </summary>
	protected virtual void RaisePropertiesChanged()
	{
		PropertiesChanged?.Invoke();
	}

	#endregion

	// TODO
	//
	///// <inheritdoc/>
	//public override IEnumerable<(Security, DataType)> GetWorkingSecurities()
	//	=>	Composition
	//		.Parameters
	//		.Where(p => p.Type == typeof(Security))
	//		.Select(p =>
	//		{
	//			var security = p.Value != null ? (Security)p.Value : Security;

	//			return security ?? throw new InvalidOperationException(LocalizedStrings.SecurityNotSpecified);
	//		})
	//		.Concat(base.GetWorkingSecurities())
	//		.Distinct();

	/// <inheritdoc/>
	public override IEnumerable<Portfolio> GetWorkingPortfolios()
		=> Composition.FindPortfolios();

	/// <inheritdoc/>
	public override IEnumerable<IOrderBookSource> OrderBookSources
		=> Composition.FindMarketDepthPanels().Cast<IOrderBookSource>();

	/// <inheritdoc/>
	protected override void DisposeManaged()
	{
		Composition = null;

		base.DisposeManaged();
	}
}
