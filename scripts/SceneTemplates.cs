namespace RustBuild;

public partial class Main
{
    /// <summary>Scene Creator, New ▾: a gun fight on a space station (Rust Royale's cutscenes/space_station.json).</summary>
    const string SceStation = """
{
  // A gun fight on a space station, built here out of plain shapes and a few Rust prefabs, 1200 m over the sea with no land, black sky and stars.
  "name": "Station Nine",
  "bars": 0.12,
  "cast": {
    "ana": { "wear": [ "hazmatsuit.spacesuit" ], "gun": "rifle.ak", "look": { "female": true, "head": "Hazel" } },
    "ben": { "wear": [ "hazmatsuit.spacesuit" ], "gun": "smg.mp5", "look": { "head": "George" } },
    "raider": { "wear": [ "hazmatsuit_scientist" ], "gun": "lmg.m249" },
    "chief": { "wear": [ "tshirt", "jacket", "pants", "shoes.boots" ], "look": { "head": "Ian", "hair": 2, "beard": 1 } }
  },
  "places": { "station": { "x": 0, "z": 0, "y": 1200, "turn": 0 } },
  "sets": {
    "station": [
      { "name": "floor", "prefab": "box", "at": [ 0, -8, -0.4 ], "size": [ 3.94, 0.4, 3.94 ], "colour": "#5c636b", "metal": 0.6, "repeat": [ 9, 5, 1, 4, 4, 0 ] },
      { "prefab": "box", "at": [ 0, -10.2, 0 ], "size": [ 0.4, 5, 3.9 ], "colour": "#39414a", "metal": 0.5, "repeat": [ 9, 1, 1, 4, 0, 0 ] },
      { "prefab": "box", "at": [ 0, 10.2, 0 ], "size": [ 0.4, 1.1, 3.9 ], "colour": "#39414a", "metal": 0.5, "repeat": [ 9, 1, 1, 4, 0, 0 ] },
      { "prefab": "box", "at": [ 0, 0, 5 ], "size": [ 21, 0.3, 0.8 ], "colour": "#707a84", "metal": 0.7, "repeat": [ 9, 1, 1, 4, 0, 0 ] },
      { "prefab": "cylinder", "at": [ 0, 10.2, 1 ], "size": [ 0.35, 4.1, 0.35 ], "colour": "#707a84", "metal": 0.7, "repeat": [ 5, 1, 1, 8, 0, 0 ] },
      { "prefab": "box", "at": [ 16, -9.9, 3.4 ], "size": [ 0.06, 0.16, 35 ], "colour": "#7fd4ff", "glow": 4, "solid": false },
      { "prefab": "box", "at": [ 34.4, 0, 0 ], "size": [ 21, 5, 0.6 ], "colour": "#434b54", "metal": 0.5 },
      { "prefab": "box", "at": [ 34.0, 0, 0 ], "size": [ 4, 3.2, 0.3 ], "colour": "#c0392b", "metal": 0.4 },
      { "name": "earth", "prefab": "ball", "at": [ 500, 1500, -1100 ], "size": 1500, "colour": "#2f6fb5", "glow": 0.25, "solid": false },
      { "name": "crates", "prefab": "box", "at": [ 11, -3.5, 0 ], "size": [ 2.2, 1.15, 1.1 ], "colour": "#8a6f3c" },
      { "prefab": "box", "at": [ 13, 4, 0 ], "size": [ 2.6, 1.15, 1.1 ], "colour": "#4d6a4a" },
      { "prefab": "box", "at": [ 24, 0, 0 ], "size": [ 3.2, 1.2, 1.1 ], "colour": "#8a6f3c" },
      { "name": "tank", "prefab": "assets/bundled/prefabs/radtown/oil_barrel.prefab", "at": [ 26, 3.4, 0 ], "hits": 5, "breaks": "boom" }
    ]
  },
  "shots": [
    {
      "name": "command", "seconds": 8, "place": "station", "hour": 1, "weather": "clear", "wait": 3, "exposure": 1.5, "fov": 22, "focus_on": "chief", "blur": 0.4,
      "sky": { "space": true, "ambient": 1.4 }, "sets": [ "station" ],
      "camera": [ [ 0, 2.2, 0.9, 1.72, 4, -0.1, 1.62 ], [ 8, 2.7, 0.55, 1.68, 4, -0.05, 1.64 ] ],
      "lights": [ { "at": [ 2.2, -1.8, 2.6 ], "colour": "#cfe8ff", "power": 2.4, "reach": 9 }, { "at": [ 6, 2, 2.4 ], "colour": "#ff6a3c", "power": 2.5, "reach": 8, "flicker": 0.5 } ],
      "people": [ { "who": "chief", "path": [ [ 0, 4, 0 ] ], "turns": [ [ 0, 180 ] ], "look": [ { "at": 0, "to": "camera", "head": 0.7 } ],
        "feel": [ { "at": 0, "how": "determined" }, { "at": 3, "how": "angry", "power": 0.7 }, { "at": 5.8, "how": "scared", "power": 0.5 } ], "body": [ { "at": 0.4, "clip": "talk" } ] } ],
      "do": [ { "at": 0.6, "what": "say", "who": "chief", "how": "radio", "text": "This is station command. They are inside the hangar. Hold the airlock, or none of us are going home." } ]
    },
    {
      "name": "hangar", "seconds": 9, "exposure": 1.6, "fov": 62, "handheld": 0.35, "keep": true,
      "sky": { "space": true, "ambient": 1.4 }, "sets": [ "station" ],
      "camera": [ [ 0, 1.5, -6.5, 3.2, 20, 2, 1 ], [ 9, 5, -7.5, 2.4, 22, 1.5, 1.2 ] ],
      "lights": [ { "at": [ 9, 0, 4.4 ], "colour": "#cfe8ff", "power": 4, "reach": 17, "shadow": true }, { "at": [ 25, 0, 4.4 ], "colour": "#ff4a2a", "power": 5, "reach": 16, "flicker": 0.6 } ],
      "people": [
        { "who": "ana", "path": [ [ 0, 6, -3.5 ], [ 2, 9.6, -3.6 ] ], "crouch": [ [ 2, 4 ], [ 5.4, 7 ] ], "shoot": [ { "at": 2.4, "until": 9, "to": "raider", "hits": 0.7, "kills": 0.09 } ] },
        { "who": "ben", "path": [ [ 0, 7, 5 ], [ 1.6, 11.4, 4.2 ] ], "shoot": [ { "at": 2, "until": 6, "to": "tank", "hits": 0.6 }, { "at": 6, "until": 9, "to": "raider" } ] },
        { "who": "raider", "count": 4, "spread": 3, "path": [ [ 0, 31, 0.5 ], [ 3, 27, 0.5 ] ], "shoot": [ { "at": 1.4, "until": 9, "to": "ana", "hits": 0.15, "kills": 0 } ] }
      ],
      "do": [
        { "when": "broken:tank", "at": 0, "what": "shake", "power": 0.8 },
        { "when": "broken:tank", "at": 0.7, "what": "say", "who": "ana", "text": "Good shot! Push forward!", "how": "radio" },
        { "when": "broken:tank", "at": 0.1, "what": "fire", "where": [ 26, 3.4, 0 ], "power": 1.4 }
      ]
    },
    {
      "name": "outside", "seconds": 7, "exposure": 1.5, "fov": 50, "keep": true, "fade_out": 1.5,
      "sky": { "space": true, "ambient": 1.4 }, "sets": [ "station" ],
      "camera": [ [ 0, -24, 40, 16, 14, 2, 0 ], [ 7, -30, 52, 20, 14, 4, 0 ] ],
      "lights": [ { "at": [ 9, 0, 4.4 ], "colour": "#cfe8ff", "power": 5, "reach": 20 }, { "at": [ 25, 0, 4.4 ], "colour": "#ff4a2a", "power": 6, "reach": 18, "flicker": 0.6 } ],
      "people": [ { "who": "ana", "path": [ [ 0, 16, 1 ], [ 5, 27, 1 ] ] }, { "who": "ben", "path": [ [ 0, 15, 4 ], [ 5, 26, 3 ] ] } ],
      "do": [ { "at": 1.2, "what": "title", "text": "STATION NINE", "about": "to be continued", "secs": 4 } ]
    }
  ]
}
""";
}
