import { beforeEach, describe, expect, it, vi } from 'vitest';
import { mountMapHost } from '../src/map-host';

const bridge = vi.hoisted(() => ({ receive: vi.fn(), dispose: vi.fn() }));
vi.mock('../src/map-host-bridge', () => ({
  MapHostBridge: class {
    receive = bridge.receive;
    dispose = bridge.dispose;
    constructor(_container: HTMLElement, post: (message: object) => void) {
      post({ v: 1, type: 'ready' });
    }
  },
}));

function host(url: string) {
  const postMessage = vi.fn();
  const page = Object.assign(new EventTarget(), {
    location: new URL(url), top: {} as EventTarget, honuaAndroid: { postMessage },
    webkit: { messageHandlers: { honuaMap: { postMessage } } },
    honuaMapReceive: undefined as ((message: unknown) => void) | undefined,
  });
  page.top = page;
  const mount = () => mountMapHost(page as unknown as Window, document.createElement('div'));
  return { page, postMessage, mount };
}

describe('native host channels', () => {
  beforeEach(() => vi.clearAllMocks());

  it.each(['https://app.honua.local', 'honua-local://app'])('exchanges messages at %s until pagehide', url => {
    const { page, postMessage, mount } = host(url);
    const deliver = (message: string) => url.startsWith('https:')
      ? page.dispatchEvent(new MessageEvent('message', { data: message }))
      : page.honuaMapReceive?.(message);
    mount();
    expect(postMessage).toHaveBeenCalledWith(JSON.stringify({ v: 1, type: 'ready' }));
    deliver('first');
    expect(bridge.receive).toHaveBeenCalledWith('first');
    page.dispatchEvent(new Event('pagehide'));
    deliver('late');
    expect(bridge.receive).toHaveBeenCalledTimes(1);
    expect(bridge.dispose).toHaveBeenCalledOnce();
  });

  it.each(['https://example.org', 'honua-local://other'])('ignores native channels exposed at %s', url => {
    const { mount, postMessage } = host(url);
    mount();
    expect(postMessage).not.toHaveBeenCalled();
  });

  it('ignores subframes of the application origin', () => {
    const { page, postMessage, mount } = host('https://app.honua.local');
    page.top = new EventTarget();
    mount();
    expect(postMessage).not.toHaveBeenCalled();
  });
});
