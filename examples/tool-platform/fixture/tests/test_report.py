from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
from report import average


class Reports(unittest.TestCase):
    def test_average(self):
        self.assertEqual(4, average([2, 6]))
