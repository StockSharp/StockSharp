namespace StockSharp.Diagram.Elements;

/// <summary>
/// Order base element.
/// </summary>
public abstract class OrderBaseDiagramElement : DiagramElement
{
	// Both registration and replacement report the life of the newly submitted order.
	// Their first socket IDs differ in saved diagrams.
	private protected sealed class OrderOutputs(OrderBaseDiagramElement owner, StaticSocketIds orderId)
	{
		private readonly DiagramSocket _registered = owner.AddOutput(orderId, LocalizedStrings.Order, DiagramSocketType.Order);
		private readonly DiagramSocket _failed = owner.AddOutput(StaticSocketIds.OrderFail, LocalizedStrings.OrderFail, DiagramSocketType.OrderFail);
		private readonly DiagramSocket _trade = owner.AddOutput(StaticSocketIds.MyTrade, LocalizedStrings.OwnTrade, DiagramSocketType.MyTrade);
		private readonly DiagramSocket _cancelled = owner.AddOutput("Cancelled", LocalizedStrings.Cancel, DiagramSocketType.Order, isDynamic: false);
		private readonly DiagramSocket _matched = owner.AddOutput("Matched", LocalizedStrings.OrderFilled, DiagramSocketType.Order, isDynamic: false);
		private readonly DiagramSocket _finished = owner.AddOutput("Finished", LocalizedStrings.Finished, DiagramSocketType.Order, isDynamic: false);

		public void Track(Order order)
		{
			var strategy = owner.Strategy;

			if (_registered.IsObserved)
			{
				order.WhenRegistered(strategy)
					.Do(ord => owner.RaiseOptionalOutput(_registered, ord.ServerTime, ord))
					.Apply(strategy);
			}

			if (_failed.IsObserved || _finished.IsObserved)
			{
				order.WhenRegisterFailed(strategy)
					.Do(fail =>
					{
						owner.RaiseOptionalOutput(_failed, fail.ServerTime, fail);
						owner.RaiseOptionalOutput(_finished, fail.ServerTime, order);
					})
					.Apply(strategy);
			}

			if (_trade.IsObserved || _matched.IsObserved || _finished.IsObserved)
			{
				order.WhenNewTrade(strategy)
					.Do(trade =>
					{
						var time = trade.Trade.ServerTime;
						owner.RaiseOptionalOutput(_trade, time, trade);

						if (!trade.Order.IsMatched())
							return;

						owner.RaiseOptionalOutput(_matched, time, order);
						owner.RaiseOptionalOutput(_finished, time, order);
					})
					.Apply(strategy);
			}

			if (_cancelled.IsObserved || _finished.IsObserved)
			{
				order.WhenCanceled(strategy)
					.Do(ord =>
					{
						var time = ord.CancelledTime ?? strategy.CurrentTime;
						owner.RaiseOptionalOutput(_cancelled, time, ord);
						owner.RaiseOptionalOutput(_finished, time, ord);
					})
					.Apply(strategy);
			}
		}
	}

	private readonly DiagramElementParam<bool> _onlineOnly;

	/// <summary>
	/// Allow transactions only when strategy is online.
	/// </summary>
	public bool OnlineOnly
	{
		get => _onlineOnly.Value;
		set => _onlineOnly.Value = value;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="OrderBaseDiagramElement"/>.
	/// </summary>
	protected OrderBaseDiagramElement()
	{
		TriggerSocket = AddInput(StaticSocketIds.Trigger, LocalizedStrings.Trigger, DiagramSocketType.Any, linkableMax: int.MaxValue);
		_onlineOnly = AddParam(nameof(OnlineOnly), true).SetDisplay(LocalizedStrings.Order, LocalizedStrings.OnlineOnly, LocalizedStrings.OnlineOnlyDescription, 1000);
	}

	/// <summary>
	/// Trigger socket.
	/// </summary>
	protected DiagramSocket TriggerSocket { get; }

	/// <summary>
	/// Can process order action.
	/// </summary>
	/// <param name="values">Values.</param>
	/// <returns>Check result.</returns>
	protected bool CanProcess(IDictionary<DiagramSocket, DiagramSocketValue> values)
	{
		if (!values.TryGetValue(TriggerSocket, out var triggerValue))
		{
			LogDebug("no trigger");
			return false;
		}

		return CanProcess(triggerValue);
	}

	/// <summary>
	/// Can process order action.
	/// </summary>
	/// <param name="triggerValue"><see cref="TriggerSocket"/> value.</param>
	/// <returns>Check result.</returns>
	protected bool CanProcess(DiagramSocketValue triggerValue)
	{
		if (triggerValue is null)
			throw new ArgumentNullException(nameof(triggerValue));

		if (triggerValue.GetValue<bool?>() == false)
			return false;

		if (ProcessingLevel > 1)
			return false;

		if (OnlineOnly && !Strategy.IsOnline)
		{
			LogVerbose("strategy is not online, transaction is not allowed.");
			return false;
		}

		return true;
	}
}
