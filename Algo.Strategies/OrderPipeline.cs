namespace StockSharp.Algo.Strategies;

using StockSharp.Algo.Statistics;

/// <summary>
/// Order tracking and processing. Handles attach/process/cancel lifecycle.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="OrderPipeline"/>.
/// </remarks>
/// <param name="stats">Statistic manager.</param>
public class OrderPipeline(IStatisticManager stats) : IEnumerable<Order>
{
	/// <inheritdoc />
	public IEnumerator<Order> GetEnumerator() => Orders.GetEnumerator();

	System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

	private class OrderInfo
	{
		public bool IsCanceled { get; set; }
		public Action<DateTime, Exception> CancelReply { get; set; }
		public decimal? ReceivedVolume { get; set; } = 0m;
		public OrderStates PrevState { get; set; } = OrderStates.None;
	}

	private readonly CachedSynchronizedDictionary<Order, OrderInfo> _ordersInfo = [];
	private IStatisticManager _stats = stats ?? throw new ArgumentNullException(nameof(stats));

	/// <summary>
	/// Swap the statistic manager (used when <see cref="Strategy.StatisticManager"/> is reassigned).
	/// </summary>
	/// <param name="stats">The new statistic manager.</param>
	public void SetStatisticManager(IStatisticManager stats)
		=> _stats = stats ?? throw new ArgumentNullException(nameof(stats));

	/// <summary>
	/// Fires when an order transitions from Pending to Active/Done.
	/// </summary>
	public event Action<Order> Registered;

	/// <summary>
	/// Fires on order state changes (non-registration).
	/// </summary>
	public event Action<Order> Changed;

	/// <summary>
	/// Fires when a new order is added to tracking.
	/// </summary>
	public event Action<Order> NewOrder;

	/// <summary>
	/// Total commission from registered orders.
	/// </summary>
	public decimal? Commission { get; private set; }

	/// <summary>
	/// Try to attach (track) an order. Returns false if the same instance is already tracked.
	/// </summary>
	public bool TryAttach(Order order)
	{
		if (order is null)
			throw new ArgumentNullException(nameof(order));

		using (_ordersInfo.EnterScope())
		{
			if (_ordersInfo.ContainsKey(order))
				return false;

			_ordersInfo.Add(order, new());
		}
		NewOrder?.Invoke(order);
		return true;
	}

	/// <summary>
	/// Process order state change. Detects registration (Pending->Active/Done)
	/// and fires appropriate events.
	/// </summary>
	public void ProcessOrder(Order order, bool isChanging)
	{
		if (order is null)
			throw new ArgumentNullException(nameof(order));

		var info = _ordersInfo.TryGetValue(order);

		// Count the order as registered on its first transition into a confirmed state. The previous state is
		// usually Pending, but an order can be confirmed without a separately observed Pending (e.g. an
		// emulator that reports the acceptance directly as Active), so None counts as not-yet-confirmed too.
		var isRegistered = info != null
			&& info.PrevState is (OrderStates.None or OrderStates.Pending)
			&& (order.State == OrderStates.Active || order.State == OrderStates.Done);

		if (info != null)
			info.PrevState = order.State;

		if (isRegistered)
		{
			_stats.AddNewOrder(order);

			// Conditional (stop/take) orders count into the statistics, but their commission is never
			// folded into the running total.
			if (order.Type != OrderTypes.Conditional && order.Commission != null)
			{
				Commission ??= 0;
				Commission += order.Commission;
			}

			Registered?.Invoke(order);
		}
		else if (isChanging)
		{
			_stats.AddChangedOrder(order);
			Changed?.Invoke(order);
		}

		if (info?.CancelReply != null && order.State.IsFinal())
			CompleteCancellation(order, order.CancelledTime ?? order.ServerTime, GetCancellationError(order));
	}

	/// <summary>
	/// Attach and immediately process an order (used for restored orders).
	/// </summary>
	public void AttachAndProcess(Order order)
	{
		TryAttach(order);
		ProcessOrder(order, false);
	}

	/// <summary>
	/// Check if the exact order instance is currently tracked.
	/// </summary>
	public bool IsTracked(Order order)
	{
		if (order is null)
			throw new ArgumentNullException(nameof(order));

		return _ordersInfo.ContainsKey(order);
	}

	/// <summary>
	/// Mark all active orders as canceled.
	/// </summary>
	public void CancelAll()
	{
		foreach (var pair in _ordersInfo.CachedPairs)
		{
			if (!pair.Value.IsCanceled && !pair.Key.State.IsFinal())
				pair.Value.IsCanceled = true;
		}
	}

	/// <summary>
	/// Mark a single tracked order as canceled. Returns <see langword="true"/> only on the transition
	/// (i.e. the order was tracked and had not been marked canceled yet), so the caller can issue the
	/// cancel exactly once.
	/// </summary>
	/// <param name="order">The order to mark.</param>
	/// <returns><see langword="true"/> if the order was newly marked canceled.</returns>
	public bool TryMarkCanceled(Order order)
		=> TryMarkCanceled(order, null);

	internal bool TryMarkCanceled(Order order, Action<DateTime, Exception> reply)
	{
		ArgumentNullException.ThrowIfNull(order);

		using (_ordersInfo.EnterScope())
		{
			if (_ordersInfo.TryGetValue(order, out var info) && (reply is null || order.State == OrderStates.Active))
			{
				// A second batch shares an in-flight cancellation, including its eventual failure.
				info.CancelReply += reply;
				if (info.IsCanceled)
					return false;

				info.IsCanceled = true;
				return true;
			}
		}

		// The order may have finished between taking the batch snapshot and dispatching its cancellation.
		reply?.Invoke(order.CancelledTime ?? order.ServerTime, GetCancellationError(order));
		return false;
	}

	private static Exception GetCancellationError(Order order)
		=> order.IsCanceled() ? null : new InvalidOperationException(LocalizedStrings.ErrorCancelling);

	internal void CompleteCancellation(Order order, DateTime time, Exception error)
	{
		Action<DateTime, Exception> reply;
		using (_ordersInfo.EnterScope())
		{
			if (!_ordersInfo.TryGetValue(order, out var info))
				return;

			reply = info.CancelReply;
			info.CancelReply = null;
			if (error != null)
				info.IsCanceled = false;
		}

		reply?.Invoke(time, error);
	}

	internal void BeginStop(bool waitAllTrades)
	{
		using (_ordersInfo.EnterScope())
		{
			foreach (var (order, info) in _ordersInfo)
			{
				info.ReceivedVolume = order.State switch
				{
					// The order balance can reflect fills that have not yet arrived on the trade stream.
					OrderStates.Active when !waitAllTrades => order.GetMatchedVolume(),
					OrderStates.Active or OrderStates.Pending => info.ReceivedVolume,
					_ => null,
				};
			}
		}
	}

	/// <summary>
	/// Account for a distinct fill received for the tracked order.
	/// </summary>
	public void AddReceivedVolume(Order order, decimal volume)
	{
		using (_ordersInfo.EnterScope())
		{
			if (_ordersInfo.TryGetValue(order, out var info))
				info.ReceivedVolume += volume;
		}
	}

	/// <summary>
	/// Get all tracked orders.
	/// </summary>
	public IEnumerable<Order> Orders => _ordersInfo.CachedKeys;

	internal bool HasPendingCancellations()
	{
		using (_ordersInfo.EnterScope())
			return _ordersInfo.Any(pair => pair.Key.State switch
			{
				OrderStates.Pending => true,
				OrderStates.Active => pair.Value.IsCanceled,
				// The order report can precede its trades, even in a single execution message.
				OrderStates.Done => pair.Value.ReceivedVolume is decimal received && received < pair.Key.GetMatchedVolume(),
				_ => false,
			});
	}

	/// <summary>
	/// Remove old completed orders.
	/// </summary>
	/// <param name="time">Minimum order time to keep.</param>
	public void RemoveDoneBefore(DateTime time)
	{
		using (_ordersInfo.EnterScope())
		{
			foreach (var order in _ordersInfo.CachedKeys.Where(order => order.State == OrderStates.Done && order.Time < time))
				_ordersInfo.Remove(order);
		}
	}

	/// <summary>
	/// Remove completed orders with non-positive volume.
	/// </summary>
	public void RemoveDoneWithNonPositiveVolume()
	{
		using (_ordersInfo.EnterScope())
		{
			foreach (var order in _ordersInfo.CachedKeys.Where(order => order.State == OrderStates.Done && order.Volume <= 0))
				_ordersInfo.Remove(order);
		}
	}

	/// <summary>
	/// Clear all tracked orders.
	/// </summary>
	public void Reset()
	{
		_ordersInfo.Clear();
		Commission = default;
	}
}
