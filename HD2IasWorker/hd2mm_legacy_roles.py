"""Resolve only physical patch layers whose precedence is unambiguous."""

from pathlib import PurePosixPath
import re


def ordered_override(stems, assigned, previous, current):
    # The caller has already found a conflicting Unit in an armor group.
    # Never override author choices, numeric aliases or reassigned slots.
    if any(stem in assigned for stem in stems):
        return False
    groups = set()
    slots = {}
    for stem in stems:
        path = PurePosixPath(stem)
        match = re.fullmatch(r'([a-f0-9]{16})\.patch_(0|[1-9][0-9]{0,3})', path.name)
        if not match:
            return False
        groups.add((path.parent, match[1]))
        slots[stem] = int(match[2])
    return (len(groups) == 1 and sorted(slots.values()) == list(range(len(stems)))
            and previous in slots and current in slots and slots[previous] < slots[current])
