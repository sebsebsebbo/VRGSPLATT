VRGSPLATT - HOW TO PLACE THE HEADSETS FOR BETTER 4D GAUSSIAN SPLATS
=====================================================================
(written 2026-11-28)

FIRST: FIX THE CAMERA-LOADING BUG
---------------------------------
Until this is fixed, 4DGaussians puts the cameras in the wrong places, so no capture
layout will look sharp. It's a one-line change, and then each model needs retraining.

  File:    ~\tools\4dgs\4DGaussians\scene\dataset_readers.py  (readCamerasFromTransforms)
  Problem: T = -w2c_t  should be  diag(1,-1,-1) * w2c_t
           The camera position's left/right (x) component comes out with the wrong sign.
           This cancels out for the standard demo scenes, where cameras orbit the scene
           centre, but not for headset captures.


WHAT YOUR RIG CLIP DID (rig_20261126_224554_quest_4d)
-----------------------------------------------------
From the camera poses, the two headsets were only about 25 cm apart but pointing about
70 degrees away from each other. That's close to the worst combination:

  - They look from nearly the same spot, so there's almost no parallax to work out
    depth from.
  - They point at different parts of the room, so little of the scene is seen by both.
  - Anything only one headset sees gets no depth check from a second view. That's where
    the streaks you see when orbiting come from.


BETTER PLACEMENT
----------------

                subject / action area
                      ( * )
                     /     \
              1.5-3 m       1.5-3 m
                   /  60-90 deg  \
            [QUEST] ----------- [PICO]
         eye height            ~0.5 m higher,
                               tilted down 20-30 deg

1. Spread them apart and aim them at the same spot.
   Put the headsets 1.5-3 m from the action, 60-90 degrees apart around it, both aimed
   at the centre of the action. The moving part must be in view of both for the whole
   clip.

2. Use different heights.
   Put one at eye level and one higher, looking down. This gives vertical parallax too,
   so tilting the view up and down won't fall apart.

3. Keep them completely still.
   Use a tripod, shelf or chair, not someone's head. 4DGaussians can't tell camera
   shake from scene motion.

4. Keep the action at least about 1 m away from both.
   Very close objects take up a big part of the image and blow up into streaks.

5. Stay inside the arc between the headsets when viewing.
   Views between the two cameras will look good. Views from behind or far outside that
   arc will always break, because nothing was ever recorded from there.


THE BIGGEST SINGLE IMPROVEMENT: RECORD A SCAN FIRST
---------------------------------------------------
None of the 2026-11-26 sessions had a SCAN. Before each 4D clip, in the same app session:

  - Walk each headset slowly around the room for 30-60 s, covering the area from many
    angles and heights.
  - Then put the headsets in position and record the clip.

The scan gives the background solid 3D shape from many views. The 4D training then only
has to explain the moving part, not guess the whole room from two viewpoints. The scan
also lets the rig step line up the Quest and PICO properly. In the last run each clip was
used as its own scan, so there was nothing real to line up against.


SMALLER THINGS THAT HELP
------------------------
  - Keep the lighting steady and avoid windows or mirrors in view. The Quest and PICO
    handle exposure differently, so steady light reduces colour mismatch between them.
  - Use textured surfaces. Plain white walls give COLMAP nothing to lock onto.
  - Start both clips at the same moment. Keep the motion moderate, since fast motion
    blurs at 12-15 fps.


SUGGESTED ORDER
---------------
  1. Make the loader fix and retrain the existing rig model, to see how much that alone
     helps.
  2. Record a new SCAN plus a clip with the layout above.
