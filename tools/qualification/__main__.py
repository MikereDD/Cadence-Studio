"""Entry point: python -m tools.qualification (see cli.py and README.md)."""
import sys

sys.dont_write_bytecode = True  # never add __pycache__ to a frozen source tree

from .cli import main  # noqa: E402

sys.exit(main())
