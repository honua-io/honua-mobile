import type { Map as MapLibre } from 'maplibre-gl';

const MAX_ALLOCATIONS_PER_SIZE = 30;

/**
 * Android WebView can report the correct WebGL dimensions after native layout while its drawing buffer
 * drops every draw without a WebGL error. Reallocate the buffer after the first frame at each new size, until
 * it keeps what is drawn. MapLibre's camera, effective DPI and GL state stay intact.
 */
export function arrangeAndroidCanvas(map: MapLibre) {
  const canvas = map.getCanvas();
  const gl = canvas.getContext('webgl2');
  if (!gl) return;
  let frame = 0;
  let width = 0;
  let height = 0;
  let allocations = 0;
  let isSettled = false;
  const refresh = () => {
    frame = 0;
    if (!canvas.width || !canvas.height || gl.isContextLost()) return;
    if (canvas.width !== width || canvas.height !== height) {
      width = canvas.width;
      height = canvas.height;
      allocations = 0;
      isSettled = false;
    }
    if (isSettled) return;
    canvas.width = width === 1 ? 2 : 1;
    // Reading the drawing-buffer extent forces WebView to allocate the intermediate size.
    void gl.drawingBufferWidth;
    canvas.width = width;
    allocations += 1;
    const isUsable = keepsDrawnPixels(gl);
    if (!isUsable && allocations < MAX_ALLOCATIONS_PER_SIZE) {
      schedule();
      return;
    }
    if (!isUsable) console.error('The WebGL drawing buffer stays blank.');
    isSettled = true;
    map.triggerRepaint();
  };
  const schedule = () => { if (!frame) frame = requestAnimationFrame(refresh); };
  map.once('render', schedule);
  map.on('resize', schedule);
  map.once('remove', () => cancelAnimationFrame(frame));
}

/** Draws one pixel and reads it back. The next frame of the map covers it. */
function keepsDrawnPixels(gl: WebGL2RenderingContext): boolean {
  const framebuffer = gl.getParameter(gl.FRAMEBUFFER_BINDING);
  const hadScissorTest = gl.isEnabled(gl.SCISSOR_TEST);
  const scissorBox = gl.getParameter(gl.SCISSOR_BOX);
  const clearColor = gl.getParameter(gl.COLOR_CLEAR_VALUE);
  const colorMask = gl.getParameter(gl.COLOR_WRITEMASK);
  const pixel = new Uint8Array(4);

  gl.bindFramebuffer(gl.FRAMEBUFFER, null);
  gl.enable(gl.SCISSOR_TEST);
  gl.scissor(0, 0, 1, 1);
  gl.colorMask(true, true, true, true);
  gl.clearColor(1, 1, 1, 1);
  gl.clear(gl.COLOR_BUFFER_BIT);
  gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, pixel);

  gl.clearColor(clearColor[0], clearColor[1], clearColor[2], clearColor[3]);
  gl.colorMask(colorMask[0], colorMask[1], colorMask[2], colorMask[3]);
  gl.scissor(scissorBox[0], scissorBox[1], scissorBox[2], scissorBox[3]);
  if (!hadScissorTest) gl.disable(gl.SCISSOR_TEST);
  gl.bindFramebuffer(gl.FRAMEBUFFER, framebuffer);
  return pixel[3] === 255;
}
