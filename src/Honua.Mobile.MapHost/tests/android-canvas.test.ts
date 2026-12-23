import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { arrangeAndroidCanvas } from '../src/android-canvas';

type Listener = () => void;

/** A canvas whose drawing buffer keeps pixels only after the given number of allocations at one size. */
function createMap(allocationsUntilUsable: number) {
  const size = { width: 320, height: 320 };
  let allocations = 0;
  let scissorEnabled = false;
  const originalState = {
    framebuffer: { name: 'map framebuffer' }, scissorBox: [1, 2, 3, 4], clearColor: [0.1, 0.2, 0.3, 0.4],
    colorMask: [true, false, true, false],
  };
  const state: Record<string, unknown> = { ...originalState };
  const gl = {
    FRAMEBUFFER_BINDING: 'framebuffer', SCISSOR_BOX: 'scissorBox', COLOR_CLEAR_VALUE: 'clearColor', COLOR_WRITEMASK: 'colorMask',
    drawingBufferWidth: 320,
    isContextLost: () => false,
    isEnabled: () => scissorEnabled,
    enable: () => { scissorEnabled = true; },
    disable: () => { scissorEnabled = false; },
    getParameter: (name: string) => state[name],
    bindFramebuffer: (_target: unknown, framebuffer: unknown) => { state.framebuffer = framebuffer; },
    scissor: (...box: number[]) => { state.scissorBox = box; },
    clearColor: (...color: number[]) => { state.clearColor = color; },
    colorMask: (...mask: boolean[]) => { state.colorMask = mask; },
    clear: vi.fn(),
    readPixels: (...args: unknown[]) => {
      if (allocations >= allocationsUntilUsable) (args[6] as Uint8Array).fill(255);
    },
  };
  const canvas = {
    get width() { return size.width; },
    set width(value: number) { size.width = value; if (value > 2) allocations += 1; },
    get height() { return size.height; },
    getContext: () => gl,
  };
  const listeners = new Map<string, Listener>();
  const listen = (name: string, listener: Listener) => { listeners.set(name, listener); };
  const map = { getCanvas: () => canvas, on: listen, once: listen, triggerRepaint: vi.fn() };
  return {
    map,
    allocations: () => allocations,
    isScissorEnabled: () => scissorEnabled,
    state,
    originalState,
    raise: (name: string) => listeners.get(name)!(),
    resize: (height: number) => { size.height = height; allocations = 0; listeners.get('resize')!(); },
  };
}

describe('the Android map canvas', () => {
  let frames: FrameRequestCallback[];
  const runFrames = () => { while (frames.length) frames.shift()!(0); };

  beforeEach(() => {
    frames = [];
    vi.stubGlobal('requestAnimationFrame', (callback: FrameRequestCallback) => frames.push(callback));
    vi.stubGlobal('cancelAnimationFrame', () => { frames = []; });
  });
  afterEach(() => { vi.unstubAllGlobals(); vi.restoreAllMocks(); });

  it('allocates the drawing buffer again until it keeps what is drawn', () => {
    const { map, allocations, raise } = createMap(3);
    arrangeAndroidCanvas(map as never);
    raise('render');
    runFrames();
    expect(allocations()).toBe(3);
    expect(map.triggerRepaint).toHaveBeenCalledTimes(1);
  });

  it('allocates a usable drawing buffer once for each size', () => {
    const { map, allocations, raise, resize, isScissorEnabled, state, originalState } = createMap(1);
    arrangeAndroidCanvas(map as never);
    raise('render');
    raise('resize');
    runFrames();
    expect(allocations()).toBe(1);
    resize(560);
    runFrames();
    expect(allocations()).toBe(1);
    expect(map.triggerRepaint).toHaveBeenCalledTimes(2);
    expect(isScissorEnabled()).toBe(false);
    expect(state).toEqual(originalState);
  });

  it('gives a new size its own attempts', () => {
    const { map, allocations, raise, resize } = createMap(30);
    arrangeAndroidCanvas(map as never);
    raise('render');
    for (let attempt = 1; attempt < 30; attempt += 1) frames.shift()!(0);
    expect(allocations()).toBe(29);
    resize(560);
    runFrames();
    expect(allocations()).toBe(30);
    expect(map.triggerRepaint).toHaveBeenCalledTimes(1);
  });

  it('does not report a drawing buffer that becomes usable at the last attempt', () => {
    const report = vi.spyOn(console, 'error').mockImplementation(() => {});
    const { map, raise } = createMap(30);
    arrangeAndroidCanvas(map as never);
    raise('render');
    runFrames();
    expect(report).not.toHaveBeenCalled();
  });

  it('reports a drawing buffer that never becomes usable', () => {
    const report = vi.spyOn(console, 'error').mockImplementation(() => {});
    const { map, raise } = createMap(Infinity);
    arrangeAndroidCanvas(map as never);
    raise('render');
    runFrames();
    expect(report).toHaveBeenCalledTimes(1);
  });
});
