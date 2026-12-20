import { readonly, ref } from 'vue'

/**
 * How long the best reading is kept before a slower one may replace it. The device's clock
 * can be corrected while a page stays open, and a reading that old no longer describes it.
 */
export const SERVER_CLOCK_SAMPLE_TTL_MS = 5 * 60_000

/**
 * The server's time as this device can tell it, so every client counts down to the same
 * server-anchored moment however wrong its own clock is. A response carrying the server's
 * now is taken to have been stamped halfway through its request; the reading from the
 * fastest request is the least uncertain one, so it is kept.
 */
export function createServerClock(local: () => number = () => Date.now()) {
  const offset = ref(0)
  let best: { roundTrip: number; at: number } | null = null

  /**
   * One reading: the server's now from a response, and the device's time when the request
   * was sent and when its answer arrived.
   */
  function sample(serverNow: string, sentAt: number, receivedAt: number) {
    const server = Date.parse(serverNow)
    const roundTrip = receivedAt - sentAt
    if (Number.isNaN(server) || roundTrip < 0) return
    if (best && roundTrip > best.roundTrip && receivedAt - best.at < SERVER_CLOCK_SAMPLE_TTL_MS)
      return
    best = { roundTrip, at: receivedAt }
    offset.value = server - (sentAt + roundTrip / 2)
  }

  return {
    /** Server time minus device time, in milliseconds. */
    offset: readonly(offset),
    sample,
    /** The server's time now, in milliseconds since the epoch. */
    now: () => local() + offset.value,
  }
}

export type ServerClock = ReturnType<typeof createServerClock>

// One server, so one offset for the whole page.
const shared = createServerClock()

export function useServerClock(): ServerClock {
  return shared
}
