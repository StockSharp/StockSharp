namespace StockSharp.Algo.Strategies.Optimization;

using GeneticSharp;

/// <summary>
/// The genetic optimizer of strategies.
/// </summary>
public class GeneticOptimizer : BaseOptimizer
{
	private class StrategyFitness : IAsyncFitness, IFitness
	{
		private readonly GeneticOptimizer _optimizer;
		private readonly Strategy _strategy;
		private readonly Func<Strategy, decimal> _calcFitness;
		private readonly DateTime _startTime;
		private readonly DateTime _stopTime;
		private readonly SemaphoreSlim _slots;
		private readonly SynchronizedDictionary<DynamicTuple, Lazy<Task<double>>> _cache = [];

		public StrategyFitness(GeneticOptimizer optimizer, Strategy strategy, Func<Strategy, decimal> calcFitness, DateTime startTime, DateTime stopTime, SemaphoreSlim slots)
		{
			_optimizer = optimizer ?? throw new ArgumentNullException(nameof(optimizer));
			_strategy = strategy ?? throw new ArgumentNullException(nameof(strategy));
			_calcFitness = calcFitness ?? throw new ArgumentNullException(nameof(calcFitness));
			_startTime = startTime;
			_stopTime = stopTime;
			_slots = slots;

			if (_strategy.Security is null)
				throw new ArgumentException(LocalizedStrings.SecurityNotSpecified, nameof(strategy));

			if (_strategy.Portfolio is null)
				throw new ArgumentException(LocalizedStrings.PortfolioNotSpecified, nameof(strategy));
		}

		double IFitness.Evaluate(IChromosome chromosome)
			=> throw new NotSupportedException();

		Task<double> IAsyncFitness.EvaluateAsync(IChromosome chromosome, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var genes = chromosome.GetGenes().Select(gene => ((IStrategyParam param, object value))gene.Value).ToArray();
			var key = new DynamicTuple([.. genes.Select(gene => gene.value)]);

			// Publish one pending score per combination. Run it outside the cache lock so other
			// combinations can use the rest of the batch while identical chromosomes share it.
			return _cache.SafeAdd(key, _ => new(() => EvaluateAsync(genes, cancellationToken))).Value;
		}

		private async Task<double> EvaluateAsync((IStrategyParam param, object value)[] genes, CancellationToken cancellationToken)
		{
			if (!_optimizer.TryConsumeIteration())
				return double.MinValue;

			// A generation submits every chromosome at once. Limit actual replays before
			// cloning a strategy or borrowing history caches for a pending combination.
			await _slots.WaitAsync(_optimizer.RunToken);
			try
			{
				return await ReplayAsync(genes, cancellationToken);
			}
			finally
			{
				_slots.Release();
			}
		}

		private async Task<double> ReplayAsync((IStrategyParam param, object value)[] genes, CancellationToken cancellationToken)
		{
			Strategy strategy;

			using (new Scope<StrategyContext>(new() { ExcludeUI = true }))
				strategy = await _strategy.CloneAsync(cancellationToken);

			strategy.Security = _strategy.Security;

			var parameters = new IStrategyParam[genes.Length];

			for (var i = 0; i < genes.Length; i++)
			{
				var (param, value) = genes[i];
				var realParam = strategy.Parameters[param.Id];
				realParam.Value = value;
				parameters[i] = realParam;
			}

			var adapterCache = _optimizer.AllocateAdapterCache();
			var storageCache = _optimizer.AllocateStorageCache();

			try
			{
				var completed = await _optimizer.TryNextRunAsync(_startTime, _stopTime,
					(pfProvider, _) =>
					{
						strategy.Portfolio = pfProvider.LookupByPortfolioName((_strategy.Portfolio?.Name).IsEmpty(Extensions.SimulatorPortfolioName));

						return new((strategy, parameters));
					},
					adapterCache,
					storageCache,
					cancellationToken);

				return completed ? (double)_calcFitness(strategy) : double.MinValue;
			}
			finally
			{
				_optimizer.FreeAdapterCache(adapterCache);
				_optimizer.FreeStorageCache(storageCache);
			}
		}
	}

	private class StrategyParametersChromosome : ChromosomeBase
	{
		private readonly (IStrategyParam param, Func<object> getValue)[] _parameters;

		public StrategyParametersChromosome((IStrategyParam, Func<object>)[] parameters)
			: base(parameters.CheckOnNull(nameof(parameters)).Length)
		{
			_parameters = parameters;

			for (var i = 0; i < Length; i++)
			{
				ReplaceGene(i, GenerateGene(i));
			}
		}

		public override IChromosome CreateNew()
			=> new StrategyParametersChromosome(_parameters);

		public override Gene GenerateGene(int geneIndex)
		{
			var (p, g) = _parameters[geneIndex];

			return new((p, g()));
		}
	}

	private class MaxIterationsTermination(GeneticOptimizer optimizer) : TerminationBase
	{
		private readonly GeneticOptimizer _optimizer = optimizer ?? throw new ArgumentNullException(nameof(optimizer));

		protected override bool PerformHasReached(IGeneticAlgorithm geneticAlgorithm)
			=> !_optimizer.HasRemainingIterations();
	}

	private GeneticAlgorithm _ga;

	private readonly Lock _iterLock = new();
	private int? _maxIterations;
	private int _consumedIterations;

	private readonly IFitnessFormulaProvider _formulaProvider;

	/// <summary>
	/// Initializes a new instance of the <see cref="GeneticOptimizer"/>.
	/// </summary>
	/// <param name="securityProvider">The provider of information about instruments.</param>
	/// <param name="portfolioProvider">The portfolio to be used to register orders. If value is not given, the portfolio with default name Simulator will be created.</param>
	/// <param name="storageRegistry">Market data storage.</param>
	/// <param name="fileSystem">File system.</param>
	public GeneticOptimizer(ISecurityProvider securityProvider, IPortfolioProvider portfolioProvider, IStorageRegistry storageRegistry, IFileSystem fileSystem)
		: this(securityProvider, portfolioProvider, storageRegistry.CheckOnNull(nameof(storageRegistry)).ExchangeInfoProvider, storageRegistry, StorageFormats.Binary, storageRegistry.DefaultDrive, new FitnessFormulaProvider(fileSystem))
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="GeneticOptimizer"/>.
	/// </summary>
	/// <param name="securityProvider">The provider of information about instruments.</param>
	/// <param name="portfolioProvider">The portfolio to be used to register orders. If value is not given, the portfolio with default name Simulator will be created.</param>
	/// <param name="exchangeInfoProvider">Exchanges and trading boards provider.</param>
	/// <param name="storageRegistry">Market data storage.</param>
	/// <param name="storageFormat">The format of market data. <see cref="StorageFormats.Binary"/> is used by default.</param>
	/// <param name="drive">The storage which is used by default. By default, <see cref="IStorageRegistry.DefaultDrive"/> is used.</param>
	/// <param name="fileSystem">File system.</param>
	public GeneticOptimizer(ISecurityProvider securityProvider, IPortfolioProvider portfolioProvider, IExchangeInfoProvider exchangeInfoProvider, IStorageRegistry storageRegistry, StorageFormats storageFormat, IMarketDataDrive drive, IFileSystem fileSystem)
		: this(securityProvider, portfolioProvider, exchangeInfoProvider, storageRegistry, storageFormat, drive, new FitnessFormulaProvider(fileSystem))
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="GeneticOptimizer"/>.
	/// </summary>
	/// <param name="securityProvider">The provider of information about instruments.</param>
	/// <param name="portfolioProvider">The portfolio to be used to register orders. If value is not given, the portfolio with default name Simulator will be created.</param>
	/// <param name="exchangeInfoProvider">Exchanges and trading boards provider.</param>
	/// <param name="storageRegistry">Market data storage.</param>
	/// <param name="storageFormat">The format of market data. <see cref="StorageFormats.Binary"/> is used by default.</param>
	/// <param name="drive">The storage which is used by default. By default, <see cref="IStorageRegistry.DefaultDrive"/> is used.</param>
	/// <param name="formulaProvider">Fitness formula provider.</param>
	public GeneticOptimizer(ISecurityProvider securityProvider, IPortfolioProvider portfolioProvider, IExchangeInfoProvider exchangeInfoProvider, IStorageRegistry storageRegistry, StorageFormats storageFormat, IMarketDataDrive drive, IFitnessFormulaProvider formulaProvider)
		: base(securityProvider, portfolioProvider, exchangeInfoProvider, storageRegistry, storageFormat, drive)
	{
		_formulaProvider = formulaProvider ?? throw new ArgumentNullException(nameof(formulaProvider));
	}

	/// <summary>
	/// <see cref="GeneticSettings"/>
	/// </summary>
	public GeneticSettings Settings { get; } = new();

	/// <summary>
	/// The event of generation change. The argument is the number of generations the search
	/// has been through, counted from one.
	/// </summary>
	/// <remarks>
	/// A genetic search runs no known number of iterations - it ends when it stops improving,
	/// and a chromosome whose fitness is already known costs no iteration at all - so
	/// generations against <see cref="GeneticSettings.GenerationsMax"/> are the only measure
	/// of how far it has come.
	/// </remarks>
	public event Action<int> GenerationChanged;

	/// <summary>
	/// Try to consume one iteration from the limit.
	/// </summary>
	/// <returns>True if iteration was consumed, false if limit reached.</returns>
	private bool TryConsumeIteration()
	{
		using (_iterLock.EnterScope())
		{
			if (_maxIterations is null)
				return true;

			if (_consumedIterations >= _maxIterations.Value)
				return false;

			_consumedIterations++;
			return true;
		}
	}

	/// <summary>
	/// Check if there are remaining iterations.
	/// </summary>
	private bool HasRemainingIterations()
	{
		using (_iterLock.EnterScope())
		{
			if (_maxIterations is null)
				return true;

			return _consumedIterations < _maxIterations.Value;
		}
	}

	private async ValueTask<GeneticAlgorithm> SetupGAAsync(
		DateTime startTime, DateTime stopTime,
		Strategy strategy,
		IEnumerable<(IStrategyParam param, object from, object to, object step, IEnumerable values)> parameters,
		Func<Strategy, decimal> calcFitness,
		ISelection selection,
		ICrossover crossover,
		IMutation mutation,
		SemaphoreSlim slots,
		CancellationToken cancellationToken)
	{
		if (strategy is null)
			throw new ArgumentNullException(nameof(strategy));

		if (parameters is null)
			throw new ArgumentNullException(nameof(parameters));

		if (_ga is not null)
			throw new InvalidOperationException("Not stopped.");

		// A genetic search is worth re-running: it lands on a set of parameters, and the only
		// way to arrive at that set again is to walk the same path. The source is the one the
		// strategy under search carries, so a caller seeds one thing and the whole run repeats.
		var random = strategy.RandomProvider;

		static decimal GetDecimalGridValue(IRandomProvider random, decimal from, decimal to, decimal step)
		{
			if (step == 0)
				throw new ArgumentException(LocalizedStrings.ChangeStepCannotBeZero);

			var min = from.Min(to);
			var max = from.Max(to);
			step = step.Abs();

			var maxIndex = decimal.Floor((max - min) / step);

			if (maxIndex > long.MaxValue)
				throw new ArgumentOutOfRangeException(nameof(step));

			return min + random.GetLong(0, (long)maxIndex) * step;
		}

		static double GetDoubleGridValue(IRandomProvider random, double from, double to, double step)
		{
			if (step == 0)
				throw new ArgumentException(LocalizedStrings.ChangeStepCannotBeZero);

			var min = from.Min(to);
			var max = from.Max(to);
			step = step.Abs();

			var maxIndex = Math.Floor((max - min) / step);

			if (double.IsNaN(maxIndex) || double.IsInfinity(maxIndex) || maxIndex > long.MaxValue)
				throw new ArgumentOutOfRangeException(nameof(step));

			return (min + random.GetLong(0, (long)maxIndex) * step).Min(max);
		}

		var paramArr = parameters.Select(t =>
		{
			var param = t.param;
			var values = t.values?.Cast<object>().ToArray();

			if (values?.Length > 0)
				return (param, () => random.GetElement(values));

			var from = t.from ?? throw new ArgumentException(LocalizedStrings.ParamDoesntContain.Put(param.Id, LocalizedStrings.From));
			var to = t.to ?? throw new ArgumentException(LocalizedStrings.ParamDoesntContain.Put(param.Id, LocalizedStrings.Until));
			var step = t.step;

			Func<object> getValue;

			var type = param.Type;
			type = type.GetUnderlyingType() ?? type;

			if (step is null && type != typeof(bool))
				throw new ArgumentException(LocalizedStrings.ParamDoesntContain.Put(param.Id, LocalizedStrings.Step));

			if (type == typeof(Unit))
			{
				var fu = (Unit)from;
				var tu = (Unit)to;
				var su = (Unit)step;

				if (fu.Type != tu.Type || su.Type != fu.Type)
					throw new ArgumentException("Unit range and step types must match.");

				getValue = () => new Unit(GetDecimalGridValue(random, fu.Value, tu.Value, su.Value), fu.Type);
			}
			else if (type == typeof(decimal))
			{
				var fd = from.To<decimal>();
				var td = to.To<decimal>();
				var sd = step.To<decimal>();

				getValue = () => GetDecimalGridValue(random, fd, td, sd);
			}
			else if (type == typeof(bool))
			{
				var fb = from.To<bool>();
				var tb = to.To<bool>();

				getValue = () => fb == tb ? fb : random.GetBool();
			}
			else if (type.IsPrimitive() || type == typeof(TimeSpan))
			{
				if (type.IsNumeric() && !type.IsNumericInteger())
				{
					var fd = from.To<double>();
					var td = to.To<double>();
					var sd = step.To<double>();

					getValue = () => GetDoubleGridValue(random, fd, td, sd).To(type);
				}
				else
				{
					var fl = type == typeof(TimeSpan) ? ((TimeSpan)from).Ticks : from.To<decimal>();
					var tl = type == typeof(TimeSpan) ? ((TimeSpan)to).Ticks : to.To<decimal>();
					var sl = type == typeof(TimeSpan) ? ((TimeSpan)step).Ticks : step.To<decimal>();

					getValue = () =>
					{
						var value = GetDecimalGridValue(random, fl, tl, sl);
						return type == typeof(TimeSpan) ? TimeSpan.FromTicks((long)value) : value.To(type);
					};
				}
			}
			else
				throw new NotSupportedException(LocalizedStrings.TypeNotSupported.Put(type));

			return (param, getValue);
		}).ToArray();

		var population = new Population(Settings.Population, Settings.PopulationMax, new StrategyParametersChromosome(paramArr));

		calcFitness ??= await _formulaProvider.CompileAsync(Settings.Fitness, cancellationToken);
		selection ??= Settings.Selection.CreateInstance<ISelection>();
		crossover ??= Settings.Crossover.CreateInstance<ICrossover>();
		mutation ??= Settings.Mutation.CreateInstance<IMutation>();

		if (mutation is SequenceMutationBase && paramArr.Length < mutation.MinChromosomeLength)
			throw new InvalidOperationException($"Optimization parameters for '{mutation.GetType()}' mutation must be at least {mutation.MinChromosomeLength}.");

		// Setup iteration limit
		using (_iterLock.EnterScope())
		{
			_maxIterations = EmulationSettings.MaxIterations > 0 ? EmulationSettings.MaxIterations : null;
			_consumedIterations = 0;
		}

		var terminations = new List<ITermination>();

		if (Settings.GenerationsStagnation > 0)
			terminations.Add(new FitnessStagnationTermination(Settings.GenerationsStagnation));

		if (Settings.GenerationsMax > 0)
			terminations.Add(new GenerationNumberTermination(Settings.GenerationsMax));

		if (_maxIterations is not null)
			terminations.Add(new MaxIterationsTermination(this));

		if (terminations.Count == 0)
			throw new InvalidOperationException("No termination set.");

		var termination = terminations.Count == 1
			? terminations[0]
			: new OrTermination([.. terminations]);

		_ga = new(population, new StrategyFitness(this, strategy, calcFitness, startTime, stopTime, slots), selection, crossover, mutation)
		{
			TaskExecutor = new ParallelTaskExecutor
			{
				MinThreads = 1,
				MaxThreads = EmulationSettings.BatchSize,
			},

			Termination = termination,

			MutationProbability = (float)Settings.MutationProbability,
			CrossoverProbability = (float)Settings.CrossoverProbability,

			Reinsertion = Settings.Reinsertion.CreateInstance<IReinsertion>(),
		};

		_ga.GenerationRan += (s, e) => GenerationChanged?.Invoke(((IGeneticAlgorithm)s).GenerationsNumber);

		return _ga;
	}

	/// <summary>
	/// Run optimization and yield completed iterations as they finish.
	/// </summary>
	/// <param name="startTime">Date in history for starting the paper trading.</param>
	/// <param name="stopTime">Date in history to stop the paper trading (date is included).</param>
	/// <param name="strategy">Strategy.</param>
	/// <param name="parameters">Parameters used to generate chromosomes.</param>
	/// <param name="calcFitness">Calc fitness value function. If <see langword="null"/> the value from <see cref="GeneticSettings.Fitness"/> will be used.</param>
	/// <param name="selection"><see cref="ISelection"/>. If <see langword="null"/> the value from <see cref="GeneticSettings.Selection"/> will be used.</param>
	/// <param name="crossover"><see cref="ICrossover"/>. If <see langword="null"/> the value from <see cref="GeneticSettings.Crossover"/> will be used.</param>
	/// <param name="mutation"><see cref="IMutation"/>. If <see langword="null"/> the value from <see cref="GeneticSettings.Mutation"/> will be used.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Async enumerable of completed (strategy, parameters) pairs.</returns>
	[CLSCompliant(false)]
	public async IAsyncEnumerable<(Strategy Strategy, IStrategyParam[] Parameters)> RunAsync(
		DateTime startTime,
		DateTime stopTime,
		Strategy strategy,
		IEnumerable<(IStrategyParam param, object from, object to, object step, IEnumerable values)> parameters,
		Func<Strategy, decimal> calcFitness = default,
		ISelection selection = default,
		ICrossover crossover = default,
		IMutation mutation = default,
		[EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();

		using var slots = new SemaphoreSlim(EmulationSettings.BatchSize);
		var ga = await SetupGAAsync(startTime, stopTime, strategy, parameters, calcFitness, selection, crossover, mutation, slots, cancellationToken);

		var estimatedIterations = Settings.Population * 1.Max(Settings.GenerationsMax);
		var maxIters = EmulationSettings.MaxIterations;
		if (maxIters > 0 && estimatedIterations > maxIters)
			estimatedIterations = maxIters;

		InitializeRunAsync(estimatedIterations, cancellationToken);
		var runToken = RunToken;

		void StopGa()
		{
			try { ga.Stop(); } catch (InvalidOperationException) { }
		}

		void StopAfterInitialGeneration(object sender, EventArgs e)
		{
			if (runToken.IsCancellationRequested)
				StopGa();
		}

		// Stop GA when cancelled
		ga.GenerationRan += StopAfterInitialGeneration;
		using var cancellationRegistration = runToken.Register(StopGa);

		var gaCompletion = Task.Run(() =>
		{
			try
			{
				if (runToken.IsCancellationRequested)
					return;

				ga.Start();
			}
			catch (Exception ex) when (runToken.IsCancellationRequested)
			{
				this.AddWarningLog("GA cancelled: {0}", ex.Message);
			}
			finally
			{
				ga.GenerationRan -= StopAfterInitialGeneration;
				CompleteChannel();
				_ga = null;
			}
		}, CancellationToken.None);

		var readerCompleted = false;
		try
		{
			await foreach (var result in ReadResultsAsync(cancellationToken))
			{
				yield return result;
			}

			readerCompleted = true;
		}
		finally
		{
			try
			{
				if (!readerCompleted)
					CancelRun();
			}
			finally
			{
				await gaCompletion.ConfigureAwait(false);
			}
		}
	}
}
