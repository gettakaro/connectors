"""The Counter-Strike: Source adapter: the shared SourceMod plugin inside the dedicated server (srcds).

See ``games/_sourcemod.py``; this module only names the game.
"""

from __future__ import annotations

from .._sourcemod import SourceModAdapter

GAME_ID = "css"
#: The pattern reads the game version from what the srcds ``version`` command prints.
GAME = SourceModAdapter(GAME_ID, "Counter-Strike: Source", r"Server version:\s+(?P<version>[0-9]+)")
