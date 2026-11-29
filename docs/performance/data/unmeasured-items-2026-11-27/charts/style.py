"""Shared look of the charts in this folder: light surface, thin marks, recessive axes.

The colours are the reference palette of the dataviz method (validated for colour-vision deficiency in this
order); text never wears a series colour.
"""
import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt

SURFACE = "#fcfcfb"
INK = "#0b0b0b"
INK2 = "#52514e"
MUTED = "#898781"
GRID = "#e1e0d9"
AXIS = "#c3c2b7"

BLUE = "#2a78d6"    # series 1: head / candidate
ORANGE = "#eb6834"  # series 2: base / control
AQUA = "#1baf7a"    # series 3
GRAY = "#b5b3ab"    # context, "no difference shown"

GOOD = "#0ca30c"      # status: faster / fewer bytes
CRITICAL = "#d03b3b"  # status: slower / more bytes / failed
WARNING = "#fab219"   # status: needs the owner's look

plt.rcParams.update({
    "figure.facecolor": SURFACE,
    "axes.facecolor": SURFACE,
    "savefig.facecolor": SURFACE,
    "font.family": ["Segoe UI", "DejaVu Sans", "sans-serif"],
    "font.size": 10,
    "text.color": INK,
    "axes.edgecolor": AXIS,
    "axes.labelcolor": INK2,
    "axes.titlesize": 12,
    "axes.titleweight": "bold",
    "axes.titlelocation": "left",
    "axes.spines.top": False,
    "axes.spines.right": False,
    "axes.grid": True,
    "axes.axisbelow": True,
    "grid.color": GRID,
    "grid.linewidth": 0.8,
    "xtick.color": MUTED,
    "ytick.color": MUTED,
    "xtick.labelcolor": INK2,
    "ytick.labelcolor": INK2,
    "legend.frameon": False,
    "lines.linewidth": 2,
})


def finish(fig, path, note=None, note_inches_below=0.1):
    """Adds the small-print note under the plot and writes the PNG."""
    if note:
        y = -note_inches_below / fig.get_figheight()
        fig.text(0.01, y, note, fontsize=8, color=MUTED, ha="left", va="top")
    fig.savefig(path, dpi=150, bbox_inches="tight")
    plt.close(fig)
