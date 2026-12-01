import { MapHostBridge } from './map-host-bridge';

interface WebViewChannel {
  addEventListener(type: 'message', handler: (event: MessageEvent) => void): void;
  postMessage(message: Record<string, unknown>): void;
}

const channel = (window as Window & { chrome?: { webview?: WebViewChannel } }).chrome?.webview;
const container = document.getElementById('map');
if (channel && container) {
  const bridge = new MapHostBridge(container, message => channel.postMessage(message));
  channel.addEventListener('message', event => bridge.receive(event.data));
  window.addEventListener('pagehide', () => bridge.dispose(), { once: true });
}
