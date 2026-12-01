import { MapHostBridge } from './map-host-bridge';

interface WindowsChannel extends EventTarget {
  postMessage(message: Record<string, unknown>): void;
}

interface StringChannel {
  postMessage(message: string): void;
}

interface MapWindow extends Window {
  chrome?: { webview?: WindowsChannel };
  honuaAndroid?: StringChannel;
  webkit?: { messageHandlers?: { honuaMap?: StringChannel } };
  honuaMapReceive?: (message: unknown) => void;
}

// Android WebView prepends InputStream.available() to the router's actual Content-Length.
// The stream estimate is a signed int and can be zero even for a large archive or a HEAD response.
function androidRoutedResponse(response: Response): Response {
  const length = response.headers.get('content-length')?.match(/^\d+,\s*(\d+)$/)?.[1];
  if (!length || !response.url) return response;
  const url = new URL(response.url);
  if (url.origin !== 'https://app.honua.local' || !/^\/(offline|proxy)\//.test(url.pathname)) return response;

  const originalHeaders = response.headers;
  const headers = new Headers(originalHeaders);
  headers.set('content-length', length);
  // Preserve the immutable header guard on network responses.
  headers.append = originalHeaders.append.bind(originalHeaders);
  headers.delete = originalHeaders.delete.bind(originalHeaders);
  headers.set = originalHeaders.set.bind(originalHeaders);
  const clone = response.clone.bind(response);
  Object.defineProperties(response, {
    headers: { value: headers },
    clone: { value: () => androidRoutedResponse(clone()) },
  });
  return response;
}

export function mountMapHost(host: MapWindow, container: HTMLElement) {
  if (host !== host.top) return;
  const windows = host.chrome?.webview;
  const android = host.honuaAndroid;
  const apple = host.webkit?.messageHandlers?.honuaMap;
  const applePage = host.location.protocol === 'honua-local:' && host.location.host === 'app';
  const native = host.location.origin === 'https://app.honua.local' ? android : applePage ? apple : undefined;
  if (!windows && !native) return;

  const fetch = host.fetch;
  if (native && native === android) {
    host.fetch = (...args) => fetch.apply(host, args).then(androidRoutedResponse);
  }

  const bridge = new MapHostBridge(container, message => {
    if (windows) windows.postMessage(message);
    else native!.postMessage(JSON.stringify(message));
  });
  const receive = (event: Event) => bridge.receive((event as MessageEvent).data);
  const target = windows ?? (native === android ? host : undefined);
  target?.addEventListener('message', receive);
  if (!target) {
    host.honuaMapReceive = message => bridge.receive(message);
    host.dispatchEvent(new Event('honua-map-receiver-ready'));
  }
  host.addEventListener('pagehide', () => {
    if (native && native === android) host.fetch = fetch;
    target?.removeEventListener('message', receive);
    delete host.honuaMapReceive;
    bridge.dispose();
  }, { once: true });
}

const container = document.getElementById('map');
if (container) mountMapHost(window, container);
