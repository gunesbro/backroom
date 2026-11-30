// @vitest-environment node
import net from 'node:net';
import { http, HttpResponse } from 'msw';
import { setupServer } from 'msw/node';
import { afterEach, beforeEach, expect, it } from 'vitest';

// Guards the patch of @mswjs/interceptors in `frontend/patches/` (mswjs/interceptors#897). The interceptor passed a
// connection through to the real network when the client began to read before its first write, and on a busy machine
// that is where Undici's write of a mocked request can land: the request then failed with "fetch failed" (the test
// hosts do not resolve), and a test waiting for its answer timed out. Here every socket's first write is held for a few
// turns of the event loop (no clock), the way a busy process delays it, and nothing listens where the request goes.

type Writable = { _write: (...args: unknown[]) => void };

const prototype = net.Socket.prototype as unknown as Writable;
const realWrite = prototype._write;
let url = '';

beforeEach(async () => {
  // A port that was free a moment ago: a request that escapes to the network is refused there.
  const probe = net.createServer();
  await new Promise<void>((resolve) => {
    probe.listen(0, '127.0.0.1', resolve);
  });
  const { port } = probe.address() as net.AddressInfo;
  await new Promise((resolve) => probe.close(resolve));
  url = `http://127.0.0.1:${String(port)}/resource`;

  const held = new WeakSet<object>();
  prototype._write = function (this: net.Socket, ...args: unknown[]) {
    if (held.has(this)) {
      realWrite.apply(this, args);
      return;
    }
    held.add(this);
    let turns = 20;
    let released = false;
    const release = () => {
      if (released) return;
      released = true;
      realWrite.apply(this, args);
    };
    this.once('error', release);
    const tick = () => {
      if (released) return;
      if (turns-- === 0) release();
      else setImmediate(tick);
    };
    tick();
  };
});

afterEach(() => {
  prototype._write = realWrite;
});

it('MockedRequest_WhenItsFirstWriteIsLate_IsAnsweredByTheMock', async () => {
  const server = setupServer(http.get(url, () => HttpResponse.text('mocked')));
  server.listen({ onUnhandledFrame: 'error' });
  try {
    const answer = await fetch(url).then(
      (response) => response.text(),
      (error: unknown) => `failed: ${String(error)}, ${String((error as Error).cause)}`,
    );

    expect(answer).toBe('mocked');
  } finally {
    server.close();
  }
});
