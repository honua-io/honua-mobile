import type { Map as MapLibre } from 'maplibre-gl';

const MAX_ALLOCATIONS_IN_A_ROW = 30;
const FRAMES_TO_CHECK_AFTER_ALLOCATION = 4;

/**
 * Android WebView can report the correct WebGL dimensions after native layout while its drawing buffer
 * drops every draw without a WebGL error. It can also swap in such a buffer after it presents a good frame.
 * Allocate the buffer again at each new size, and whenever a frame of the map did not reach it. The first frames
 * after an allocation are checked, and later only the frame on which the map comes to rest. A buffer counts as
 * working once it kept all of the first frames, so buffers that break one after another reach the limit.
 * MapLibre's camera, effective DPI and GL state stay intact.
 */
export function arrangeAndroidCanvas(map: MapLibre) {
  const canvas = map.getCanvas();
  const gl = canvas.getContext('webgl2');
  if (!gl) return;
  let animationFrame = 0;
  let width = 0;
  let height = 0;
  let allocations = 0;
  let framesToCheck = 0;
  const isNewSize = () => canvas.width !== width || canvas.height !== height;
  const allocate = () => {
    animationFrame = 0;
    if (!canvas.width || !canvas.height || gl.isContextLost()) return;
    if (isNewSize()) allocations = 0;
    width = canvas.width;
    height = canvas.height;
    canvas.width = width === 1 ? 2 : 1;
    // Reading the drawing-buffer extent forces WebView to allocate the intermediate size.
    void gl.drawingBufferWidth;
    canvas.width = width;
    allocations += 1;
    framesToCheck = FRAMES_TO_CHECK_AFTER_ALLOCATION;
    map.triggerRepaint();
  };
  const schedule = () => { if (!animationFrame) animationFrame = requestAnimationFrame(allocate); };
  const checkFrame = () => {
    if (animationFrame || gl.isContextLost()) return;
    if (isNewSize()) {
      schedule();
    } else if (keepsDrawnPixels(gl)) {
      if (!framesToCheck) allocations = 0;
    } else if (allocations < MAX_ALLOCATIONS_IN_A_ROW) {
      schedule();
    } else {
      framesToCheck = 0;
      console.error('The WebGL drawing buffer stays blank.');
    }
  };
  map.on('render', () => {
    if (framesToCheck > 0) framesToCheck -= 1;
    else if (!isNewSize()) return;
    checkFrame();
  });
  map.on('idle', checkFrame);
  map.on('resize', () => { if (isNewSize()) schedule(); });
  map.once('remove', () => cancelAnimationFrame(animationFrame));
}

/** Tells whether the frame that was just drawn is in the drawing buffer, and leaves the frame as it was. */
function keepsDrawnPixels(gl: WebGL2RenderingContext): boolean {
  const framebuffer = gl.getParameter(gl.FRAMEBUFFER_BINDING);
  gl.bindFramebuffer(gl.FRAMEBUFFER, null);
  const isKept = readFirstPixel(gl)[3] === 255 || keepsProbe(gl);
  gl.bindFramebuffer(gl.FRAMEBUFFER, framebuffer);
  return isKept;
}

function readFirstPixel(gl: WebGL2RenderingContext): Uint8Array {
  const pixel = new Uint8Array(4);
  gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, pixel);
  return pixel;
}

/** A map without a background is transparent too, so draw an opaque pixel, read it back and take it away. */
function keepsProbe(gl: WebGL2RenderingContext): boolean {
  const original = readFirstPixel(gl);
  const hadScissorTest = gl.isEnabled(gl.SCISSOR_TEST);
  const scissorBox = gl.getParameter(gl.SCISSOR_BOX);
  const clearColor = gl.getParameter(gl.COLOR_CLEAR_VALUE);
  const colorMask = gl.getParameter(gl.COLOR_WRITEMASK);

  gl.enable(gl.SCISSOR_TEST);
  gl.scissor(0, 0, 1, 1);
  gl.colorMask(true, true, true, true);
  gl.clearColor(1, 1, 1, 1);
  gl.clear(gl.COLOR_BUFFER_BIT);
  const isKept = readFirstPixel(gl)[3] === 255;
  gl.clearColor(original[0] / 255, original[1] / 255, original[2] / 255, original[3] / 255);
  gl.clear(gl.COLOR_BUFFER_BIT);

  gl.clearColor(clearColor[0], clearColor[1], clearColor[2], clearColor[3]);
  gl.colorMask(colorMask[0], colorMask[1], colorMask[2], colorMask[3]);
  gl.scissor(scissorBox[0], scissorBox[1], scissorBox[2], scissorBox[3]);
  if (!hadScissorTest) gl.disable(gl.SCISSOR_TEST);
  return isKept;
}
