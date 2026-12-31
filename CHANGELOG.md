# Changelog

## 1.2.1 — 2026-12-30

- **Free streaming channels can be paused for more than a minute.** They do not come from the Tablo, and
  their providers keep only the last 36-60 seconds, so a longer pause lost its place. The app now
  keeps the video itself while you watch, on the Fire TV: up to 30 minutes, 600 MB or a third of the free
  space, whichever is least (around 10 minutes on a Stick with 1.2 GB free). It is deleted when you stop
  watching or change channel. With too little space, the channel plays as before. Antenna channels are unchanged.

## 1.2.0 — 2026-12-27

- **A live channel that hits an error recovers again.** Since 1.1.2 the app never heard about player
  errors, so it did not retry: the picture froze until you backed out and tuned again. It also
  watches for a picture that stops without an error, which damaged reception can cause, and
  rejoins live by itself.
- **A recording that ends closes the player again**, the same fault.
- **Multi-view: the channel you pick gets bigger** (75% of the width) with two or three channels, with
  show titles, and captions under the small picture when there are two. ↑ / ↓ go back to equal sizes.
- **Multi-view leaves commercials by itself**, for a channel that is not in one. ← / → also hold it
  off for a minute. These need tablo-web 1.3.0 or later.
- **Menu shows what you are watching**: the time, the title, when it ends and the description.
- **The bar at the bottom hides itself** after four seconds.
- **While paused, the title moves around the screen** instead of sitting still over the picture.
- Live channels are named by network where that is clearer ("4.2 Fox" rather than a call sign).
- The guide no longer comes up empty when the app has been open for days.
- Free channels that publish an id instead of a film's name now show the name.

## 1.1.3 — 2026-10-26

- **Pausing live TV names the episode on screen.** The title was fixed when the channel was
  opened, so a channel left on through several shows paused to the name of the first one. It now
  shows what is airing at the moment you are watching - the next episode once it starts, or the
  earlier one if you have rewound back into it.
- **The Live TV list is up to date when you come back to it.** It was not refreshed while
  something was playing, so pausing a show overnight and pressing Back showed the previous day's
  listings. It now refreshes the moment you leave the player and when the Fire TV wakes up.

## 1.1.2 — 2026-10-17

- **No more crashes during long viewing.** The player kept every copy of the live channel's
  playlist it was handed - and that playlist only grows while a channel is tuned - so memory
  climbed until the Stick killed the app (in minutes on a 2nd-gen Stick). Each one is now let go
  of at once; memory stays flat.
- **Much lighter on the Stick while playing.** The page behind the video is hidden instead of just
  covered, so it stops redrawing itself: the app's CPU during live TV drops by about half.
- The player's read-ahead buffer is capped at 40 MB (about 17 seconds of the heaviest channel).
- **The daily guide reload is spread across the 3am hour** instead of starting on the stroke of
  three. A DVR is usually shared with other things that reload their own guide, and a full load is
  hundreds of calls: measured on a gen-4 box, one client reloading made it refuse connections for
  about five minutes, four at once for nearly thirty — and one of those came back with a partial
  guide. Each install now picks a minute at random on first run and keeps it.

## 1.1.1 — 2026-09-19

- **Channel up/down responds at once.** Every press was working out what is on now across the
  whole guide first — forty thousand airings, every start time parsed, on the Stick's own
  processor — before it would even show the channel banner, which is what made a press take a
  second or more. The answer is now prepared once and kept until the guide reloads or a programme
  in it starts or ends, and a press never waits for it: the list is refreshed in the background,
  and fetched up front while a live channel is starting.

## 1.1.0 — 2026-09-18

- **Multi-view through tablo-web.** The app broadcasts tablo-web's discovery query (UDP 8788) every
  minute; a server that answers, is connected to the same Tablo and offers multi-view is signed in
  to with the same Tablo account, and a Multi-view tab appears. The in-app server passes the page's
  multi-view calls through to it, and the combined stream plays in the native player straight from
  the server: ← → move the sound (an audio-track change, plus a note to the server to move its
  border), Back stops. No server, no tab.
- **Start multi-view is a full-width button above the channels**, not a corner one. On a D-pad,
  Up from a channel is aligned with the tabs and went straight past a corner button to them; now
  one press of Up from any channel lands on Start.
- Tested end to end on a Fire TV Stick against tablo-web 1.2.0 on Windows: the tab appears within a
  minute of the server coming up, two antenna channels play as one picture, → and ← move the sound
  (the server's yellow border follows once the player's buffer catches up), and Back stops the
  multi-view and frees the DVR's tuners. Ran 15 minutes without a stumble.

## 1.0.0 — 2026-09-17

First public release.

- Live TV (antenna and free streaming channels), recordings and a 14-day guide, all from the remote.
- Talks to the DVR directly: an in-app server answers the bundled tablo-web interface, and a native
  player plays the DVR's MPEG-2/AC3 streams in hardware — no server, no transcoding.
- Live TV: channel up/down (Center tunes a pending change at once), pause, rewind and fast-forward.
- Recordings play from a VOD copy of the DVR's playlist, so they start at the beginning and seek.
- Sign-in remembered in Android's encrypted storage; the guide is kept on the device and reloaded at
  most once a day.
- Remote navigation: a straight-ahead target now always wins over a nearer diagonal one, so Left and
  Right travel along the header.
- Updates itself from GitHub releases.
