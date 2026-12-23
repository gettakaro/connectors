package io.takaro.minecraft.core.pairing;

import java.util.Random;
import java.util.function.DoubleSupplier;

/**
 * How long to wait before the next connection attempt on the pairing path: 5 seconds, doubling up
 * to 5 minutes, plus random jitter of up to a quarter of the wait. A retry time from Takaro
 * replaces the step for one attempt.
 */
public final class PairingBackoff {
    static final long BASE_MILLIS = 5_000;
    static final long CAP_MILLIS = 300_000;
    static final long RETRY_JITTER_MILLIS = 30_000;

    private final long baseMillis;
    private final long capMillis;
    private final long retryJitterMillis;
    private final DoubleSupplier random;
    private int attempts;

    public PairingBackoff() {
        this(BASE_MILLIS, CAP_MILLIS, RETRY_JITTER_MILLIS, new Random()::nextDouble);
    }

    /** Tests shorten the numbers and fix the jitter. {@code random} yields values in [0, 1). */
    public PairingBackoff(long baseMillis, long capMillis, long retryJitterMillis, DoubleSupplier random) {
        this.baseMillis = baseMillis;
        this.capMillis = capMillis;
        this.retryJitterMillis = retryJitterMillis;
        this.random = random;
    }

    /** The wait before the next attempt; every call counts as one more attempt in a row. */
    public synchronized long nextMillis() {
        long wait = Math.min(baseMillis << Math.min(attempts, 20), capMillis);
        attempts++;
        return wait + (long) (random.getAsDouble() * 0.25 * wait);
    }

    /** The wait Takaro asked for, for this attempt only. */
    public synchronized long retryAfterMillis(long seconds) {
        long clamped = Math.max(1, Math.min(seconds, 3600));
        return clamped * 1000 + (long) (random.getAsDouble() * retryJitterMillis);
    }

    public synchronized void reset() {
        attempts = 0;
    }
}
