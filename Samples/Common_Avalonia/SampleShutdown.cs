namespace StockSharp.Samples;

using System;
using System.Diagnostics;
using System.Threading.Tasks;

using Ecng.Common;
using Ecng.Logging;

internal static class SampleShutdown
{
	public static void Report(Exception error)
	{
		try
		{
			if (LogManager.Instance?.Application is { } application)
			{
				application.AddErrorLog(error);
				return;
			}
		}
		catch (Exception loggingError)
		{
			Trace.TraceError(new AggregateException(error, loggingError).ToString());
			return;
		}

		Trace.TraceError(error.ToString());
	}

	public static void Dispose(object value)
	{
		try
		{
			value.DoDispose();
		}
		catch (Exception error)
		{
			Report(error);
		}
	}

	public static async ValueTask DisposeAsync(object value)
	{
		try
		{
			await value.DoDisposeAsync();
		}
		catch (Exception error)
		{
			Report(error);
		}
	}
}
