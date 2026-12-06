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
    fetch: vi.fn<typeof fetch>(), location: new URL(url), top: {} as EventTarget, honuaAndroid: { postMessage },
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

  it('signals WebKit after its receiver accepts messages', () => {
    const { page, mount } = host('honua-local://app');
    page.addEventListener('honua-map-receiver-ready', () => page.honuaMapReceive?.('init'));
    mount();
    expect(bridge.receive).toHaveBeenCalledWith('init');
  });

  it('preserves native fetch options and only corrects the intercepted response length', async () => {
    const { page, mount } = host('https://app.honua.local');
    const fetch = page.fetch;
    const origin = page.location.origin;
    const responses = ['/proxy/scene/archive', '/assets/asset.js'].map(path => {
      const response = new Response('a', { status: 206, headers: { 'Content-Length': '0, 1' } });
      Object.defineProperty(response, 'url', { value: origin + path });
      return response;
    });
    fetch.mockResolvedValueOnce(responses[0]).mockResolvedValueOnce(responses[1]);
    const options = { signal: new AbortController().signal, headers: { Range: 'bytes=2147483648-' } };
    mount();
    const routed = await page.fetch('/proxy/scene/archive', options);
    expect(fetch).toHaveBeenCalledWith('/proxy/scene/archive', options);
    expect(routed).toBe(responses[0]);
    expect(routed.headers.get('Content-Length')).toBe('1');
    expect(routed.status).toBe(206);
    expect(await routed.text()).toBe('a');
    expect((await page.fetch('/assets/asset.js')).headers.get('Content-Length')).toBe('0, 1');
    page.dispatchEvent(new Event('pagehide'));
    expect(page.fetch).toBe(fetch);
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

  it('verifies event.origin on Android WebView window messages', () => {
    const { page, mount } = host('https://app.honua.local');
    mount();

    // Trusted application origin is accepted.
    page.dispatchEvent(new MessageEvent('message', {
      data: 'trusted-origin',
      origin: 'https://app.honua.local',
    }));
    // Native Android WebView.postWebMessage delivers empty origin with null source.
    page.dispatchEvent(new MessageEvent('message', {
      data: 'native-android',
      origin: '',
      source: null,
    }));

    // Untrusted origins and opaque/sandboxed origins are rejected.
    page.dispatchEvent(new MessageEvent('message', {
      data: 'evil-origin',
      origin: 'https://evil.example',
    }));
    page.dispatchEvent(new MessageEvent('message', {
      data: 'cleartext-origin',
      origin: 'http://app.honua.local',
    }));
    page.dispatchEvent(new MessageEvent('message', {
      data: 'opaque-origin',
      origin: 'null',
    }));
    page.dispatchEvent(new MessageEvent('message', {
      data: 'spoofed-source',
      origin: '',
      source: window,
    }));

    expect(bridge.receive).toHaveBeenCalledTimes(2);
    expect(bridge.receive).toHaveBeenNthCalledWith(1, 'trusted-origin');
    expect(bridge.receive).toHaveBeenNthCalledWith(2, 'native-android');
  });

  it('verifies event.origin on Windows WebView2 channel messages', () => {
    const webview = Object.assign(new EventTarget(), { postMessage: vi.fn() });
    const page = Object.assign(new EventTarget(), {
      fetch: vi.fn<typeof fetch>(),
      location: new URL('http://127.0.0.1:4173/map-host/map-host.html'),
      top: {} as EventTarget,
      chrome: { webview },
    });
    page.top = page;

    mountMapHost(page as unknown as Window, document.createElement('div'));

    webview.dispatchEvent(new MessageEvent('message', { data: 'native-webview2' }));
    webview.dispatchEvent(new MessageEvent('message', {
      data: 'native-webview2-source',
      origin: '',
      source: webview as unknown as MessageEventSource,
    }));
    webview.dispatchEvent(new MessageEvent('message', {
      data: 'same-origin',
      origin: 'http://127.0.0.1:4173',
    }));
    webview.dispatchEvent(new MessageEvent('message', {
      data: 'untrusted',
      origin: 'https://evil.example',
    }));
    webview.dispatchEvent(new MessageEvent('message', {
      data: 'opaque',
      origin: 'null',
    }));

    expect(bridge.receive).toHaveBeenCalledTimes(3);
    expect(bridge.receive).toHaveBeenNthCalledWith(1, 'native-webview2');
    expect(bridge.receive).toHaveBeenNthCalledWith(2, 'native-webview2-source');
    expect(bridge.receive).toHaveBeenNthCalledWith(3, 'same-origin');
  });

  it('rejects opaque null and spoofed empty-origin messages when Windows host origin is opaque', () => {
    const webview = Object.assign(new EventTarget(), { postMessage: vi.fn() });
    const page = Object.assign(new EventTarget(), {
      fetch: vi.fn<typeof fetch>(),
      location: { origin: 'null', protocol: 'file:', host: '' },
      top: {} as EventTarget,
      chrome: { webview },
    });
    page.top = page;

    mountMapHost(page as unknown as Window, document.createElement('div'));

    webview.dispatchEvent(new MessageEvent('message', {
      data: 'opaque-origin',
      origin: 'null',
    }));
    webview.dispatchEvent(new MessageEvent('message', {
      data: 'spoofed-source',
      origin: '',
      source: window,
    }));
    webview.dispatchEvent(new MessageEvent('message', {
      data: 'native-webview2',
      origin: '',
      source: null,
    }));

    expect(bridge.receive).toHaveBeenCalledTimes(1);
    expect(bridge.receive).toHaveBeenCalledWith('native-webview2');
  });
});
