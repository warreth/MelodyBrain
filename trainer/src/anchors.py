"""Fixed benchmark anchors used by the synthetic seed and evaluate.py."""

from __future__ import annotations

from dataclasses import dataclass


@dataclass(frozen=True)
class Anchor:
    artist: str
    title: str
    genre: str
    tags: tuple[str, ...]
    year: int


ANCHORS: tuple[Anchor, ...] = (
    Anchor("Daft Punk", "One More Time", "electronic", ("electronic", "french house", "disco"), 2001),
    Anchor("Daft Punk", "Around the World", "electronic", ("electronic", "french house", "dance"), 1997),
    Anchor("Arctic Monkeys", "Do I Wanna Know?", "indie", ("indie rock", "alternative", "rock"), 2013),
    Anchor("Arctic Monkeys", "505", "indie", ("indie rock", "alternative", "rock"), 2007),
    Anchor("Radiohead", "Creep", "rock", ("alternative rock", "rock", "90s"), 1992),
    Anchor("Radiohead", "Karma Police", "rock", ("alternative rock", "art rock", "90s"), 1997),
    Anchor("Kendrick Lamar", "HUMBLE.", "hiphop", ("hip hop", "rap", "west coast"), 2017),
    Anchor("Kendrick Lamar", "Alright", "hiphop", ("hip hop", "rap", "conscious"), 2015),
    Anchor("Charlotte de Witte", "Kali", "techno", ("techno", "acid", "minimal"), 2019),
    Anchor("Amelie Lens", "In My Mind", "techno", ("techno", "peak time", "dark"), 2018),
    Anchor("Tame Impala", "The Less I Know the Better", "indie", ("indie", "psychedelic", "dream pop"), 2015),
    Anchor("Tame Impala", "Let It Happen", "indie", ("indie", "psychedelic", "electronic"), 2015),
    Anchor("Dua Lipa", "Levitating", "pop", ("pop", "dance pop", "disco"), 2020),
    Anchor("The Weeknd", "Blinding Lights", "pop", ("pop", "synth pop", "80s"), 2019),
)
