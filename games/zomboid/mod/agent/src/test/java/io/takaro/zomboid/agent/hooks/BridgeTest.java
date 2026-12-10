package io.takaro.zomboid.agent.hooks;

import org.junit.jupiter.api.Test;

import static org.junit.jupiter.api.Assertions.assertDoesNotThrow;

/** The agent test classpath has no game jar, like the launcher JVMs premain also runs in. */
class BridgeTest {

    @Test
    void classInitialisesWithoutTheGameJar() {
        assertDoesNotThrow(() -> Class.forName("io.takaro.zomboid.agent.hooks.Bridge", true,
                BridgeTest.class.getClassLoader()));
    }
}
