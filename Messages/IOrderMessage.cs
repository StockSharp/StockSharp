namespace StockSharp.Messages;

/// <summary>
/// Interface describes an order's state message.
/// </summary>
public interface IOrderMessage :
	ISecurityIdMessage, ILocalTimeMessage, IServerTimeMessage, IComplexIdMessage,
	IGeneratedMessage, ISeqNumMessage, ICurrencyMessage, ISystemMessage
{
	/// <summary>
	/// Order identifier, independent of the trade identifier on a combined execution.
	/// </summary>
	new long? Id => ((IComplexIdMessage)this).Id;

	/// <summary>
	/// String order identifier, independent of the trade identifier on a combined execution.
	/// </summary>
	new string StringId => ((IComplexIdMessage)this).StringId;

	/// <summary>
	/// <see cref="Sides"/>, or <see langword="null"/> when the message states none.
	/// </summary>
	Sides? Side { get; }

	/// <summary>
	/// Order state.
	/// </summary>
	OrderStates? State { get; }

	/// <summary>
	/// <see cref="TimeInForce"/>
	/// </summary>
	TimeInForce? TimeInForce { get; }

	/// <summary>
	/// Order expiry time. The default is <see langword="null" />, which mean (GTC).
	/// </summary>
	/// <remarks>
	/// If the value is equal <see langword="null" />, order will be GTC (good til cancel). Or uses exact date.
	/// </remarks>
	DateTime? ExpiryDate { get; set; }

	/// <summary>
	/// <see cref="Type"/>
	/// </summary>
	OrderTypes? Type { get; }

	/// <summary>
	/// Order contracts balance.
	/// </summary>
	decimal? Balance { get; }

	/// <summary>
	/// Order price.
	/// </summary>
	decimal Price { get; }

	/// <summary>
	/// Number of contracts in the order.
	/// </summary>
	decimal? Volume { get; }
}