@file:OptIn(androidx.compose.ui.test.ExperimentalTestApi::class, androidx.compose.ui.ExperimentalComposeUiApi::class, androidx.compose.foundation.ExperimentalFoundationApi::class)

package com.dev.Tvivo.ui.browse

import androidx.compose.ui.input.InputMode
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.platform.LocalInputModeManager
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.SideEffect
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
class ProtectedResumePromptTest {
    @get:Rule val compose = createComposeRule()

    @Test fun remoteSelectsResumeOrStartOverAction() {
        var selected = ""
        compose.setContent {
            TvivoTheme {
                CompositionLocalProvider(LocalIsTelevision provides true) {
                    val input = LocalInputModeManager.current
                    SideEffect { input.requestInputMode(InputMode.Keyboard) }
                    ResumePrompt("Fixture movie", 754_000L,
                        onResume = { selected = "resume" },
                        onStartOver = { selected = "start-over" }, onDismiss = {})
                }
            }
        }
        val resume = compose.onNodeWithText("Resume from 12:34")
        resume.performSemanticsAction(SemanticsActions.RequestFocus) { it() }
        resume.performKeyInput { pressKey(Key.Enter) }
        compose.runOnIdle { assertEquals("resume", selected) }

        val startOver = compose.onNodeWithText("Start over")
        startOver.performSemanticsAction(SemanticsActions.RequestFocus) { it() }
        startOver.performKeyInput { pressKey(Key.Enter) }
        compose.runOnIdle { assertEquals("start-over", selected) }
    }
}
