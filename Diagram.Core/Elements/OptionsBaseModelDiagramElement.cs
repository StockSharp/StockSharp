namespace StockSharp.Diagram.Elements;

/// <summary>
/// Base class for options elements based on <see cref="IBlackScholes"/> model.
/// </summary>
/// <typeparam name="TModel"><see cref="IBlackScholes"/> implementation.</typeparam>
public abstract class OptionsBaseModelDiagramElement<TModel> : DiagramElement
	where TModel : class, IBlackScholes
{
	/// <summary>
	/// Initializes a new instance of the <see cref="OptionsBaseModelDiagramElement{TModel}"/>.
	/// </summary>
	protected OptionsBaseModelDiagramElement()
	{
		AddInput(StaticSocketIds.BlackScholes, LocalizedStrings.Model, DiagramSocketType.BlackScholes, ProcessModel);
	}

	/// <summary>
	/// <see cref="IBlackScholes"/>.
	/// </summary>
	protected TModel Model { get; private set; }

	/// <inheritdoc />
	protected override void OnReseted()
	{
		base.OnReseted();

		Model = null;
	}

	/// <summary>
	/// Process model socket.
	/// </summary>
	/// <param name="value"><see cref="DiagramSocketValue"/>.</param>
	protected virtual void ProcessModel(DiagramSocketValue value)
	{
		Model = (TModel)value.GetValue<IBlackScholes>();
	}

	/// <summary>
	/// <see cref="Model"/> changed.
	/// </summary>
	/// <param name="time">Time.</param>
	protected virtual void ProcessModel(DateTime time) { }
}

internal sealed class OptionBasketSubscriptions(bool includeUnderlying)
{
	private readonly Dictionary<SecurityId, Subscription> _quotes = [];

	public void Update(DiagramStrategy strategy, BasketBlackScholes basket)
	{
		// Both views need the option quotes. The position chart receives the asset price on its own input.
		var required = new Dictionary<SecurityId, Security>();
		if (basket is not null)
		{
			foreach (var model in basket.InnerModels.ToArray())
			{
				if (includeUnderlying && model.UnderlyingAsset is { } asset)
					required.TryAdd(asset.ToSecurityId(), asset);

				if (model.Option is { } option)
					required.TryAdd(option.ToSecurityId(), option);
			}
		}

		foreach (var id in _quotes.Keys.ToArray())
		{
			if (required.Remove(id))
				continue;

			strategy.UnSubscribe(_quotes[id]);
			_quotes.Remove(id);
		}

		foreach (var (id, security) in required)
		{
			var subscription = new Subscription(DataType.Level1, security);
			strategy.Subscribe(subscription);
			_quotes.Add(id, subscription);
		}
	}
}
