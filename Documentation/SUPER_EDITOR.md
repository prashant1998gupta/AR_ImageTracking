# Super Editor

**Tools > ARRISE > Super Editor.** Drop the printed picture and its video, press **Create**.

It needs ffmpeg once per computer: `winget install Gyan.FFmpeg`, then restart Unity Hub and Unity.

## What it does by itself

1. Pairs pictures with videos by file name. Drop as many as you like at once.
2. Scores how well each picture can be tracked, and says what to improve.
3. Recognises the video: normal, green or blue screen, transparent (WebM, ProRes 4444, GIF), or colour + mask.
4. Converts it to one H.264 MP4 that plays in every phone browser. See-through video is stored as colour + mask in one file.
5. Finds the printed artwork inside the video and lines the two up. If there is none, the video is centred.
6. Makes the result you ticked:

| | Light web page | Unity scene |
|---|---|---|
| Result | `WebGLBuild/<Name>_Lite/`, ready to upload | `Assets/Scenes_1/<Name>.unity`, then build as usual |
| Size without the video | about 0.15 MB | about 12 MB |
| Use it for | videos on pictures | 3D models, games, anything custom |

The page folder goes on any **https** address as it is. The video is inside, so no CDN or CORS setup is needed.

**Try it with this computer's camera** opens the page on this PC. Hold the print, or a phone showing the picture, up to the webcam.

## Changing something later

**Open earlier** loads a campaign again. Unchanged videos are not converted twice. Creating a Unity scene again replaces that scene, after asking.

Converted videos and campaign files are in `ARVideos/`. Keep that folder: Unity builds copy their videos from it.

## Old scenes

- Scenes that use the `Imagine/ChromaKeyCutout` material switch to the new green-screen removal by themselves, on the picture and in the floating view.
- `CDNARVideoController > Video Format` sets it by hand. `Screen Removal` tunes it.
- Transparent **WebM is not shown see-through on iPhone** by Unity. Run it through the Super Editor and use the MP4.

## Keeping Unity builds small

Every picture listed in `Assets/Imagine/ImageTracker/Resources/ImageTrackerGlobalSettings` ships with every build, also the ones the scene does not use. The BookCover scene came to 40 MB with all 20 pictures listed. Before building, remove the pictures of other campaigns from that list. The light web page only ever contains its own pictures.

## Fixing a result

| What you see | What to do |
|---|---|
| Parts of the subject are see-through | Lower **Screen removal** |
| Remains of the green screen | Raise **Screen removal** |
| Wrong kind of video detected | Set **Background** by hand |
| Video sits in the wrong place | Untick **Place it automatically** and move it |
| Page misbehaves on a phone | Add `?ardebug=1` to the address: it shows speed, tracking state and errors |

## When AR freezes on a phone

`ar-safety.js` is in the light page and in the iTracker WebGL template. It looks for freezes that raise no error and gets the page going again:

| What froze | What it does |
|---|---|
| Camera picture stopped, muted or taken away by the phone | Lets go of the camera and opens it again. After two tries it asks for a tap |
| Video paused by the phone, or standing still | Plays it again, then reloads it at the same place |
| "Enable Sound" cover stayed on the screen | Closes on the first tap, whatever the phone answers |
| Graphics taken away while in the background | Light page: draws on a new surface. Unity page: restarts once, because Unity cannot rebuild its graphics |
| Tracker stuck: the AR stays glued to one spot while the camera moves on (Unity page) | Reports "lost" and looks for the picture again |
| Tracking or drawing stopped | Restarts that part, or the page |

**To see what happened:** open the same address with `?ardebug=1` in the same tab, also after a reload. The panel shows the live state and, under **LAST TIME**, the last freeze with the steps before it. If analytics is on, the same is sent as `ar_error`.

**For a build that already exists:** copy `Assets/WebGLTemplates/iTracker/ar-safety.js` next to its `index.html`, and add this line just before `</body>`:

`<script src="ar-safety.js"></script>`

## From a script

`Unity -batchmode -quit -projectPath <project> -executeMethod Arrise.SuperEditor.SuperBuilder.FromCommandLine -campaign <file.campaign.json>`
