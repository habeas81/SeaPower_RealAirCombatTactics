# To-do

Open work for Real Air Combat Tactics. Move items to the README patch notes when they ship.

## Next up

- **Public Beta compatibility (`AI._objectToDestroy` missing).** Players on the game's Public Beta branch can't load
  missions: `MissingFieldException: Field not found: SeaPower.ObjectBase SeaPower.AI._objectToDestroy`. Their game
  code differs from the 0.9.3 release (it has `Aircraft.FixedUpdateBody`). Plan: switch the dev install to the beta,
  decompile it, see what replaced the field, then support both builds and add a startup compatibility check that
  switches the mod off cleanly instead of blocking mission load. Reported by arko7 and others (2026-11-27).

## Planned

- **Ship and ground pulse-Doppler radars can be notched too (look-down rule).** The notch only works with clutter
  behind the target, i.e. the radar looking down on it. `NotchModel.IsNotched` currently only lets airborne radars
  notch. The same look-down rule would make ships almost never notchable (the target would have to be below the
  mast-top radar) but would make hilltop ground radars notchable against aircraft in valleys. Before enabling: classify
  ship/ground radars (pulse-Doppler vs pulse/CW; unknown names default to pulse-Doppler today), possibly use
  height above the surface with Earth curvature instead of a flat 300 ft margin, and check the effect on ship and SAM
  balance.

- **React to a radar lock before a missile is fired (RWR "spiked" reaction).** Today the defence only reacts to
  missiles. A bomber or strike aircraft whose RWR shows a hostile fighter radar locked on it should do something before
  the shot: turn away, beam, or descend. Needs design first: which aircraft roles react, how it interacts with a
  committed strike (weapons status / Jettison settings), with formations, and with crew skill. Seen in testing
  2026-11-30: A-6G 7002 flew straight on while an F-15C locked it and closed for an AIM-9 shot.
