import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { arrangeAndroidCanvas } from '../src/android-canvas';

const OPAQUE = [37, 102, 184, 255];
const TRANSPARENT = [0, 0, 0, 0];

/** A map on a canvas whose drawing buffer drops every draw while isBroken is set. */
function createMap(background = OPAQUE) {
  const size = { width: 320, height: 320 };
  const originalState = {
    framebuffer: { name: 'map framebuffer' }, scissorBox: [1, 2, 3, 4], clearColor: [0.1, 0.2, 0.3, 0.4],
    colorMask: [true, false, true, false], hasScissorTest: false,
  };
  const state: Record<string, unknown> = { ...originalState };
  const buffer = { isBroken: false, isContextLost: false, allocations: 0, pixel: TRANSPARENT, onAllocate: () => {} };
  const draw = (pixel: number[]) => { if (!buffer.isBroken) buffer.pixel = pixel; };
  const gl = {
    FRAMEBUFFER_BINDING: 'framebuffer', SCISSOR_BOX: 'scissorBox', COLOR_CLEAR_VALUE: 'clearColor', COLOR_WRITEMASK: 'colorMask',
    drawingBufferWidth: 320,
    isContextLost: () => buffer.isContextLost,
    isEnabled: () => state.hasScissorTest,
    enable: () => { state.hasScissorTest = true; },
    disable: () => { state.hasScissorTest = false; },
    getParameter: (name: string) => state[name],
    bindFramebuffer: (_target: unknown, framebuffer: unknown) => { state.framebuffer = framebuffer; },
    scissor: (...box: number[]) => { state.scissorBox = box; },
    clearColor: (...color: number[]) => { state.clearColor = color; },
    colorMask: (...mask: boolean[]) => { state.colorMask = mask; },
    clear: () => draw((state.clearColor as number[]).map(channel => Math.round(channel * 255))),
    readPixels: (...args: unknown[]) => (args[6] as Uint8Array).set(buffer.pixel),
  };
  const canvas = {
    get width() { return size.width; },
    set width(value: number) {
      size.width = value;
      buffer.pixel = TRANSPARENT;
      if (value > 2) { buffer.allocations += 1; buffer.onAllocate(); }
    },
    get height() { return size.height; },
    getContext: () => gl,
  };
  const listeners = new Map<string, () => void>();
  const listen = (name: string, listener: () => void) => { listeners.set(name, listener); };
  const map = { getCanvas: () => canvas, on: listen, once: listen, triggerRepaint: vi.fn() };
  arrangeAndroidCanvas(map as never);
  return {
    map, buffer, state, originalState,
    render: () => { buffer.pixel = TRANSPARENT; draw(background); listeners.get('render')!(); },
    rest: () => listeners.get('idle')!(),
    resize: (height: number) => { size.height = height; listeners.get('resize')!(); },
    remove: () => listeners.get('remove')!(),
  };
}

describe('the Android map canvas', () => {
  let frames: FrameRequestCallback[];
  const runFrame = () => frames.shift()?.(0);

  beforeEach(() => {
    frames = [];
    vi.stubGlobal('requestAnimationFrame', (callback: FrameRequestCallback) => frames.push(callback));
    vi.stubGlobal('cancelAnimationFrame', () => { frames = []; });
  });
  afterEach(() => { vi.unstubAllGlobals(); vi.restoreAllMocks(); });

  it('allocates a drawing buffer that works once for each size', () => {
    const { buffer, render, rest, resize } = createMap();
    const showFrames = () => { for (let count = 0; count < 10; count += 1) { render(); rest(); runFrame(); } };
    showFrames();
    expect(buffer.allocations).toBe(1);
    resize(560);
    showFrames();
    expect(buffer.allocations).toBe(2);
  });

  it('allocates again until a frame of the map reaches the drawing buffer', () => {
    const { map, buffer, render } = createMap();
    buffer.onAllocate = () => { buffer.isBroken = buffer.allocations < 3; };
    for (let count = 0; count < 10; count += 1) { render(); runFrame(); }
    expect(buffer.allocations).toBe(3);
    expect(map.triggerRepaint).toHaveBeenCalledTimes(3);
  });

  it('replaces a drawing buffer that breaks after a good frame', () => {
    const { buffer, render } = createMap();
    render(); runFrame(); render();
    expect(buffer.allocations).toBe(1);
    buffer.isBroken = true;
    render();
    buffer.onAllocate = () => { buffer.isBroken = false; };
    runFrame(); render(); runFrame();
    expect(buffer.allocations).toBe(2);
    expect(buffer.pixel).toEqual(OPAQUE);
  });

  it('replaces a drawing buffer that breaks long after its allocation once the map rests', () => {
    const { buffer, render, rest } = createMap();
    for (let count = 0; count < 20; count += 1) { render(); runFrame(); }
    buffer.isBroken = true;
    render();
    expect(frames).toEqual([]);
    rest();
    runFrame();
    expect(buffer.allocations).toBe(2);
  });

  it('leaves the pixels and the GL state of a transparent map as they were', () => {
    const { buffer, render, rest, state, originalState } = createMap([10, 20, 30, 40]);
    render(); runFrame(); render(); rest(); runFrame();
    expect(buffer.allocations).toBe(1);
    expect(buffer.pixel).toEqual([10, 20, 30, 40]);
    expect(state).toEqual(originalState);
  });

  it('stops and reports a drawing buffer that never works, and tries again at a new size', () => {
    const report = vi.spyOn(console, 'error').mockImplementation(() => {});
    const { buffer, render, resize } = createMap();
    buffer.isBroken = true;
    for (let count = 0; count < 50; count += 1) { render(); runFrame(); }
    expect(buffer.allocations).toBe(30);
    expect(report).toHaveBeenCalledTimes(1);
    resize(560);
    for (let count = 0; count < 5; count += 1) { runFrame(); render(); }
    expect(buffer.allocations).toBe(35);
  });

  it('stops when every drawing buffer of a moving map breaks after a good frame', () => {
    const report = vi.spyOn(console, 'error').mockImplementation(() => {});
    const { buffer, render } = createMap();
    buffer.onAllocate = () => { buffer.isBroken = false; };
    for (let count = 0; count < 300; count += 1) { render(); runFrame(); render(); buffer.isBroken = true; }
    expect(buffer.allocations).toBe(30);
    expect(report).toHaveBeenCalledTimes(1);
  });

  it('allows a full set of attempts again after a drawing buffer proved to work', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
    const { buffer, render, rest } = createMap();
    for (let count = 0; count < 10; count += 1) { render(); runFrame(); }
    buffer.isBroken = true;
    render(); rest();
    for (let count = 0; count < 50; count += 1) { runFrame(); render(); }
    expect(buffer.allocations).toBe(31);
  });

  it('leaves the canvas alone while the context is lost and after the map is removed', () => {
    const { buffer, render, rest, remove } = createMap();
    buffer.isContextLost = true;
    render(); rest();
    expect(frames).toEqual([]);
    buffer.isContextLost = false;
    render();
    remove();
    runFrame();
    expect(buffer.allocations).toBe(0);
  });
});
