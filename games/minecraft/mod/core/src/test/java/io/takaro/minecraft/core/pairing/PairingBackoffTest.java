package io.takaro.minecraft.core.pairing;

import org.junit.jupiter.api.Test;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

class PairingBackoffTest {

    @Test
    void waitsDoubleFromFiveSecondsUpToFiveMinutes() {
        PairingBackoff backoff = new PairingBackoff(5_000, 300_000, 30_000, () -> 0);
        long[] expected = {5, 10, 20, 40, 80, 160, 300, 300};
        for (long seconds : expected) {
            assertEquals(seconds * 1000, backoff.nextMillis());
        }
    }

    @Test
    void jitterStaysWithinAQuarterOfTheWait() {
        PairingBackoff low = new PairingBackoff(5_000, 300_000, 30_000, () -> 0);
        PairingBackoff high = new PairingBackoff(5_000, 300_000, 30_000, () -> 0.999999);
        for (int i = 0; i < 10; i++) {
            long base = low.nextMillis();
            long top = high.nextMillis();
            assertEquals(base, Math.min(5_000L << i, 300_000));
            assertTrue(top >= base && top <= base * 1.25, base + " " + top);
        }
    }

    @Test
    void resetStartsOverAtFiveSeconds() {
        PairingBackoff backoff = new PairingBackoff(5_000, 300_000, 30_000, () -> 0);
        backoff.nextMillis();
        backoff.nextMillis();
        backoff.reset();
        assertEquals(5_000, backoff.nextMillis());
    }

    @Test
    void aRetryTimeFromTakaroAddsUpToThirtySecondsAndLeavesTheStepAlone() {
        PairingBackoff low = new PairingBackoff(5_000, 300_000, 30_000, () -> 0);
        PairingBackoff high = new PairingBackoff(5_000, 300_000, 30_000, () -> 0.999999);
        assertEquals(120_000, low.retryAfterMillis(120));
        long retry = high.retryAfterMillis(120);
        assertTrue(retry >= 120_000 && retry < 150_000, "" + retry);
        low.nextMillis();
        low.retryAfterMillis(60);
        assertEquals(10_000, low.nextMillis(), "a retry time is not a failed attempt");
    }

    @Test
    void defaultsUseTheDocumentedNumbers() {
        long first = new PairingBackoff().nextMillis();
        assertTrue(first >= 5_000 && first <= 6_250, "" + first);
    }

    @Test
    void aRetryTimeFromTakaroIsKeptWithinSaneBounds() {
        PairingBackoff backoff = new PairingBackoff(5_000, 300_000, 30_000, () -> 0);
        assertEquals(1_000, backoff.retryAfterMillis(-5));
        assertEquals(1_000, backoff.retryAfterMillis(0));
        assertEquals(3_600_000, backoff.retryAfterMillis(Long.MAX_VALUE));
    }
}
