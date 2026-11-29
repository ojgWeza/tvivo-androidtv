@file:OptIn(androidx.compose.ui.test.ExperimentalTestApi::class, androidx.compose.ui.ExperimentalComposeUiApi::class, androidx.compose.foundation.ExperimentalFoundationApi::class)

package com.dev.Tvivo.ui

import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.InputMode
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.platform.LocalInputModeManager
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.semantics.SemanticsActions
import com.dev.Tvivo.data.repository.HomeCard
import com.dev.Tvivo.data.repository.HomeShelf
import com.dev.Tvivo.ui.adaptive.LocalIsTelevision
import com.dev.Tvivo.ui.components.ShelfRow
import com.dev.Tvivo.ui.home.ContentType
import com.dev.Tvivo.ui.theme.TvivoTheme
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], qualifiers = "w1280dp-h720dp-mdpi")
class ProtectedShelfReachabilityTest {
    @get:Rule val compose = createComposeRule()

    @Test fun populatedForYouShelfCardAndSeeAllAreDpadReachableAndOpen() {
        var opened = ""
        var seeAllOpened = false
        compose.setContent {
            TvivoTheme {
                CompositionLocalProvider(LocalIsTelevision provides true) {
                    val inputMode = LocalInputModeManager.current
                    androidx.compose.runtime.SideEffect { inputMode.requestInputMode(InputMode.Keyboard) }
                    Column(Modifier.fillMaxSize()) {
                        ShelfRow(
                            shelf = fixtureShelf(),
                            rowRequester = androidx.compose.ui.focus.FocusRequester(),
                            onSeeAll = { seeAllOpened = true },
                            onOpen = { opened = it.item.title },
                            onContextMenu = {}
                        )
                    }
                }
            }
        }

        val header = compose.onNodeWithTag("see-all-__my_suggestions")
        compose.waitUntil(5_000) { runCatching { header.assertExists(); true }.getOrDefault(false) }
        header.performSemanticsAction(SemanticsActions.RequestFocus) { it() }
        header.assertIsFocused()
        header.assertIsDisplayed().performKeyInput { pressKey(Key.Enter) }
        compose.runOnIdle { assertEquals(true, seeAllOpened) }

        // The header's Down path restores focus to the remembered/first visible card.
        header.performKeyInput { pressKey(Key.DirectionDown) }
        val card = compose.onNodeWithTag("shelf-card-MOVIES:1")
        compose.waitUntil(5_000) { runCatching { card.assertIsFocused(); true }.getOrDefault(false) }
        card.performKeyInput { pressKey(Key.DirectionUp) }
        compose.waitUntil(5_000) { runCatching { header.assertIsFocused(); true }.getOrDefault(false) }
        header.performKeyInput { pressKey(Key.DirectionDown) }
        compose.waitUntil(5_000) { runCatching { card.assertIsFocused(); true }.getOrDefault(false) }
        card.performKeyInput { pressKey(Key.Enter) }
        compose.runOnIdle { assertEquals("Fixture For You title", opened) }
    }
}

private fun fixtureShelf() = HomeShelf(
    id = "__my_suggestions",
    title = "For You",
    type = ContentType.MOVIES,
    cards = listOf(HomeCard(ContentType.MOVIES,
        com.dev.Tvivo.ui.browse.BrowseItem(1, "Fixture For You title", null, "mp4"))),
    totalCount = 2,
    hasSeeAllDestination = true
)
