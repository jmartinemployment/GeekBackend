import assert from "node:assert/strict";
import { describe, it } from "node:test";

import { VideoSceneInputSchema, VideoSceneSchema } from "../src/contracts.ts";

describe("screen_clip scenes", () => {
  const scene = {
    sceneId: "gmail-install",
    chapterTitle: "Connect Gmail",
    narrationText: "Start with Gmail. Click install, and sign in through your browser.",
    visualPreset: "screen_clip",
    layers: [
      {
        kind: "screen_clip",
        mediaId: "80000000-0000-4000-8000-000000000080",
        props: { trimStartSec: 1, zooms: [{ atSec: 0.5, durationSec: 2, centerX: 0.25, centerY: 0.5, scale: 2 }] },
      },
    ],
  };

  it("are accepted as tool input and read back from GeekAPI", () => {
    assert.equal(VideoSceneInputSchema.parse(scene).visualPreset, "screen_clip");
    assert.equal(VideoSceneSchema.parse(scene).visualPreset, "screen_clip");
  });
});
