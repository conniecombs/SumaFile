# Drag-select that scrolls: design

Decided with the user on 2026-11-29: option A (scroll at the edges, plus the wheel) and a drag-select that can start
on the empty part of a row.

## Intent

A drag-select (marquee) could not reach past the pane: nothing scrolled while it was dragged, and it selected only
the rows on screen. In the Details view of a folder longer than the pane there was also almost nowhere to start
one, because a press anywhere on a row selected or dragged that row.

## Goals

- While a marquee is dragged, the list scrolls when the pointer nears the top or bottom edge or passes it, faster
  the further it goes, and when the wheel is turned.
- Every row the rectangle has passed stays selected, on screen or not. Ctrl still reverses the rows it touches.
- A marquee can start on the empty part of a row. A click there still selects the row; the icon and the name still
  drag the row.
- Both panes, all three views (Details, List, Tiles).

## Non-goals

- Horizontal scrolling: the lists do not scroll sideways.
- Touch: a finger on a row scrolls the list. A marquee from a row is for a mouse or a pen.
- Esc to cancel a marquee.

## Anti-goals

- Selecting thousands of rows one at a time, on every pointer move.
- A marquee that selects other rows than the ones under it after the folder changed.
- Breaking a plain click on a row, or the drag of a row by its icon or name.

## Approaches

- **A. Scroll at the edges, plus the wheel (chosen).** Explorer's way.
- **B. Wheel only.** The same change underneath, less to discover, awkward on a trackpad.
- **C. Leave the drag; click, scroll, Shift-click.** No work; a drag still cannot reach past the screen.

A and B need the same change underneath, which is most of the work: the rectangle has to belong to the list, and
the rows it touches have to be worked out without the rows being on screen.

## How it works

- **The rectangle is in the list's own space.** Row 0 is at the origin, and scrolling moves nothing. A list keeps
  only the rows on screen as controls, so where rows lie is read from those (`MarqueeLayout.FromSamples`): every
  view has rows of one size at an even pitch. For tiles the panel's cell size fills in what one line on screen
  cannot tell. The start of the marquee is kept in that space; on every move the pointer is brought into it through
  any one row on screen.
- **The rows touched** are index arithmetic (`MarqueeLayout.Touched`), and a selection is runs of indexes
  (`IndexRanges`). The list is given only the runs that differ from what it has (`SelectRange`, `DeselectRange`),
  at most every 50 ms, because each change is told to the rest of the window, which counts the selection.
- **Scrolling.** A timer runs while a marquee is dragged. Within 24 pixels of the top or bottom edge, and past it,
  the list scrolls: 60 pixels a second at the band's inner edge, 10 more for each pixel further, 6,000 at most
  (`MarqueeScroll`). The wheel scrolls three rows a notch: the file area holds the pointer during the drag, so the
  wheel is passed on by hand. However the list scrolled, the marquee follows.
- **Starting on a row.** The file area listens to pointer events the list has handled. A press on a row that is not
  on its icon or the text of its name (`FileRowView.IsOnIconOrName`: the name is as wide as its text, not as its
  column) is remembered. Released without moving, it was a click, which the list handled as before. Moved four
  pixels, it becomes the marquee; if the list sees the move first and starts its own drag of the row, that drag is
  called off (`MarqueeTakesListDrag`).
- **When the rows change under it** (the folder refreshed, or the pane was resized in the Tiles view), the marquee
  ends with what it has selected.

## Calls I made

- The row's icon and the text of its name are the row; everything else on it is empty space, the other columns'
  text included. A press on a button or a text box in a row is theirs.
- Ctrl is read when the marquee starts, not on every move.
- The speeds, the 24-pixel band, three rows a notch, and the four-pixel drag threshold.

## Verification

The rules are tested in Core (`MarqueeGeometryTests`); source-shape tests hold the wiring
(`PaneGestureSourceShapeTests`). The gesture itself runs only in the UI smoke's real-mouse steps (`marquee-scroll`,
with `-PointerInput`), which CI does not pass: it has to be run on a Windows PC, or tried by hand.
