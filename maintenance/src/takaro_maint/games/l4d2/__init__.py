"""The Left 4 Dead 2 adapter: the shared SourceMod plugin inside the dedicated server (srcds).

See ``games/_sourcemod.py``; this module only names the game.
"""

from __future__ import annotations

from .._sourcemod import SourceModAdapter

GAME_ID = "l4d2"
#: The pattern reads the game version from what the srcds ``version`` command prints.
GAME = SourceModAdapter(GAME_ID, "Left 4 Dead 2", r"^Version (?P<version>[0-9.]+) \(left4dead2\)")
