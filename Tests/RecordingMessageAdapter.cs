namespace StockSharp.Tests;

sealed class RecordingMessageAdapter : MessageAdapter
{
	private readonly CachedSynchronizedList<Message> _inMessages = [];

	public RecordingMessageAdapter(IdGenerator transactionIdGenerator = null)
		: base(transactionIdGenerator ?? new IncrementalIdGenerator())
	{
	}

	public IReadOnlyList<Message> InMessages => _inMessages.Cache;

	protected override ValueTask OnSendInMessageAsync(Message message, CancellationToken cancellationToken)
	{
		_inMessages.Add(message);
		return default;
	}

	public override ValueTask<IMessageAdapter> CloneAsync(CancellationToken cancellationToken)
		=> new(new RecordingMessageAdapter(TransactionIdGenerator));
}
