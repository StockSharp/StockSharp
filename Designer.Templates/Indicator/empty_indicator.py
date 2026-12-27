import clr
import random

clr.AddReference("Ecng.Serialization")
clr.AddReference("StockSharp.BusinessEntities")
clr.AddReference("StockSharp.Algo")
clr.AddReference("StockSharp.Algo.Indicators")

from Ecng.Serialization import SettingsStorageExtensions
from StockSharp.Algo.Indicators import BaseIndicator, DecimalIndicatorValue
from indicator_extensions import *

clr.ImportExtensions(SettingsStorageExtensions)

class empty_indicator(BaseIndicator):
    """
    Sample indicator demonstrating saving and loading parameters.

    Doc https://doc.stocksharp.com/topics/designer/strategies/using_code/python/create_own_indicator.html
    
    Changes input price on +20% or -20%.
    """
    def __init__(self):
        super(empty_indicator, self).__init__()
        self._change = 20
        self._counter = 0
        self._isFormed = False
        # where the random decisions below come from - replace it with random.Random(seed)
        # to repeat a run, or with a stub to state in a test what the values will be
        self.random_source = random.Random()

    @property
    def Change(self) -> int:
        return self._change

    @Change.setter
    def Change(self, value):
        self._change = value
        self.Reset()

    def CalcIsFormed(self):
        """Determines if the indicator has received sufficient inputs to be considered formed."""
        return self._isFormed

    def Reset(self):
        """Resets the indicator's state and internal counters."""
        super(empty_indicator, self).Reset()
        self._isFormed = False
        self._counter = 0

    def OnProcess(self, input):
        """
        Processes the incoming indicator value and applies a random change.
        
        :param input: The incoming indicator value.
        :return: A new DecimalIndicatorValue after applying changes.
        """
        # Every 10th call, try to return an empty value
        if self.random_source.randint(0, 10) == 0:
            return DecimalIndicatorValue(self, input.Time)

        if self._counter == 5:
            # For example, our indicator needs 5 inputs to become formed
            self._isFormed = True
        self._counter += 1

        value = to_decimal(input)

        # Apply random change of +/- _change percent to the current value
        value += value * self.random_source.randint(-self._change, self._change) / 100.0

        result = DecimalIndicatorValue(self, value, input.Time)
        # Mark value as final based on a random decision
        result.IsFinal = bool(self.random_source.getrandbits(1))
        return result

    def LoadAsync(self, storage, cancellationToken):
        """
        Loads the indicator parameters from persistent storage.
        
        :param storage: The settings storage to load from.
        :param cancellationToken: The token that cancels the load.
        :return: The task of the load.
        """
        task = super(empty_indicator, self).LoadAsync(storage, cancellationToken)
        self.Change = storage.GetValue("Change", self.Change)
        return task

    def SaveAsync(self, storage, cancellationToken):
        """
        Saves the indicator parameters to persistent storage.
        
        :param storage: The settings storage to save to.
        :param cancellationToken: The token that cancels the save.
        :return: The task of the save.
        """
        task = super(empty_indicator, self).SaveAsync(storage, cancellationToken)
        storage.SetValue("Change", self.Change)
        return task

    def __str__(self):
        return f"Change: {self.Change}"

    def ToString(self):
        return str(self)
