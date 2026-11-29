@file:OptIn(androidx.compose.ui.test.ExperimentalTestApi::class, androidx.compose.ui.ExperimentalComposeUiApi::class, androidx.compose.foundation.ExperimentalFoundationApi::class)

package com.dev.Tvivo.ui.shell

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.focusable
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.input.InputMode
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.platform.LocalInputModeManager
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.tv.material3.Text
import com.dev.Tvivo.ui.adaptive.LocalIsTelevision
import com.dev.Tvivo.ui.theme.AppColors
import com.dev.Tvivo.ui.theme.TvivoTheme
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], qualifiers = "w1280dp-h720dp-mdpi")
class ProtectedArabicSearchTest {
    @get:Rule val compose = createComposeRule()

    @Test fun remoteSwitchesToArabicTypesCharactersAndHandsFocusToOfflineResult() {
        var opened = ""
        compose.setContent {
            var query by remember { mutableStateOf("") }
            val first = remember { FocusRequester() }
            val resultFocus = remember { FocusRequester() }
            TvivoTheme {
                CompositionLocalProvider(LocalIsTelevision provides true) {
                    val mode = LocalInputModeManager.current
                    SideEffect { mode.requestInputMode(InputMode.Keyboard) }
                    Column(Modifier.fillMaxSize().background(AppColors.Bg)) {
                        TvSearchKeyboard(query, { query = it }, emptyList(), {}, {},
                            { resultFocus.requestFocus() }, first, resultFocus, {},
                            initialLanguage = TvSearchLanguage.ENGLISH)
                        Text("عنوان تجريبي", Modifier.focusRequester(resultFocus).focusable()
                            .clickable { opened = "عنوان تجريبي" }.testTag("arabic-fixture-result"))
                        Text(query, Modifier.testTag("arabic-query"))
                    }
                }
            }
        }
        val firstEnglishKey = compose.onNodeWithTag("tv-search-key-0")
        compose.waitUntil(5_000) { runCatching { firstEnglishKey.assertIsFocused(); true }.getOrDefault(false) }
        // Reach the language action using the actual row/column D-pad links.
        compose.onNodeWithTag("tv-search-key-0").performKeyInput { pressKey(Key.DirectionDown) }
        compose.onNodeWithTag("tv-search-key-14").performKeyInput { pressKey(Key.DirectionDown) }
        repeat(11) { compose.onNodeWithTag("tv-search-key-${28 + it}").performKeyInput { pressKey(Key.DirectionRight) } }
        compose.onNodeWithTag("tv-search-key-39").performKeyInput { pressKey(Key.Enter) }
        compose.onNodeWithContentDescription("ا").assertExists()
        compose.onNodeWithContentDescription("ا").performKeyInput { pressKey(Key.Enter) }
        compose.onNodeWithTag("arabic-query").assertTextEquals("ا")

        // Done is the last key; Down transfers to the fixture result and OK opens it.
        val keys = tvSearchKeys(TvSearchLanguage.ARABIC)
        val doneIndex = keys.lastIndex
        compose.onNodeWithTag("tv-search-key-$doneIndex")
            .performSemanticsAction(SemanticsActions.RequestFocus) { it() }
        compose.onNodeWithTag("tv-search-key-$doneIndex").performKeyInput { pressKey(Key.Enter) }
        compose.onNodeWithTag("arabic-fixture-result").assertIsFocused()
        compose.onNodeWithTag("arabic-fixture-result").performKeyInput { pressKey(Key.Enter) }
        compose.runOnIdle { assertEquals("عنوان تجريبي", opened) }
    }
}
