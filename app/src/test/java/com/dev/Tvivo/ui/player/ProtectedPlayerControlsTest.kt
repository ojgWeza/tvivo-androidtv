@file:OptIn(androidx.compose.ui.test.ExperimentalTestApi::class, androidx.compose.ui.ExperimentalComposeUiApi::class, androidx.compose.foundation.ExperimentalFoundationApi::class)

package com.dev.Tvivo.ui.player

import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.ui.input.InputMode
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.platform.LocalInputModeManager
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createComposeRule
import com.dev.Tvivo.ui.adaptive.LocalIsTelevision
import com.dev.Tvivo.ui.theme.TvivoTheme
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], qualifiers = "w1280dp-h720dp-mdpi")
class ProtectedPlayerControlsTest {
    @get:Rule val compose = createComposeRule()

    @Test fun remoteActivatesPauseAndTenSecondSeekWithoutOpeningPlayback() {
        var paused = false
        var seekDelta = 0L
        compose.setContent {
            TvivoTheme {
                CompositionLocalProvider(LocalIsTelevision provides true) {
                    val input = LocalInputModeManager.current
                    androidx.compose.runtime.SideEffect { input.requestInputMode(InputMode.Keyboard) }
                    PlayerOverlay(
                        state = PlayerOverlayState(title = "Offline fixture", isLive = false,
                            isPlaying = true, seekable = true, positionMs = 45_000, durationMs = 600_000),
                        visible = true, onToggleOverlay = {}, onBack = {},
                        onPlayPause = { paused = true }, onSeek = { seekDelta = it },
                        onScrub = {}, onAudio = {}, onSubtitle = {}, onNext = {}, onStartOver = {},
                        onSeekKey = { direction, _ -> seekDelta = direction * 10_000L }
                    )
                }
            }
        }
        val pause = compose.onNodeWithTag("player_play_pause")
        pause.performSemanticsAction(SemanticsActions.RequestFocus) { it() }
        pause.performKeyInput { pressKey(Key.Enter) }
        compose.runOnIdle { assertEquals(true, paused) }

        val forward = compose.onNodeWithTag("player_forward")
        forward.performSemanticsAction(SemanticsActions.RequestFocus) { it() }
        // Controls visible: Left/Right move focus between buttons; OK on the button seeks (same as c58cb01).
        forward.assertIsFocused().performKeyInput { pressKey(Key.Enter) }
        compose.runOnIdle { assertEquals(10_000L, seekDelta) }
        // Controls hidden: PlayerActivity routes Left/Right to seeking through this key map.
        assertEquals(HiddenPlayerKeyAction.SeekForward,
            HiddenPlayerKeyMap.action(android.view.KeyEvent.KEYCODE_DPAD_RIGHT, false, true))
        assertEquals(HiddenPlayerKeyAction.SeekBack,
            HiddenPlayerKeyMap.action(android.view.KeyEvent.KEYCODE_DPAD_LEFT, false, true))
    }
}
