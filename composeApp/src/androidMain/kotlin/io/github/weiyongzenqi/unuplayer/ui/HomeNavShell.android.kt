package io.github.weiyongzenqi.unuplayer.ui

import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.DateRange
import androidx.compose.material.icons.filled.History
import androidx.compose.material.icons.filled.Movie
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.VideoLibrary
import androidx.compose.material.icons.outlined.DateRange
import androidx.compose.material.icons.outlined.History
import androidx.compose.material.icons.outlined.Movie
import androidx.compose.material.icons.outlined.Settings
import androidx.compose.material.icons.outlined.VideoLibrary
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.NavigationRail
import androidx.compose.material3.NavigationRailItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import io.github.weiyongzenqi.unuplayer.domain.DesktopLayout

private data class Destination(
    val tab: UnUTab,
    val title: String,
    val icon: ImageVector,
    val selectedIcon: ImageVector,
)

private val destinations = listOf(
    Destination(UnUTab.MEDIA_SOURCE, "影视源", Icons.Outlined.Movie, Icons.Filled.Movie),
    Destination(UnUTab.ANIME, "番剧", Icons.Outlined.VideoLibrary, Icons.Filled.VideoLibrary),
    Destination(UnUTab.SCHEDULE, "时间表", Icons.Outlined.DateRange, Icons.Filled.DateRange),
    Destination(UnUTab.RECENT, "最近播放", Icons.Outlined.History, Icons.Filled.History),
    Destination(UnUTab.SETTINGS, "设置", Icons.Outlined.Settings, Icons.Filled.Settings),
)

/** 宽屏把导航移到侧边。页面始终由同一内容槽持有，分屏调整宽度时不重建当前页面。 */
@Composable
actual fun HomeNavShell(
    selectedTab: UnUTab,
    onSelectTab: (UnUTab) -> Unit,
    desktopLayout: DesktopLayout,
    scheduleAvailable: Boolean,
    content: @Composable (PaddingValues) -> Unit,
) {
    BoxWithConstraints(Modifier.fillMaxSize()) {
        val rail = maxWidth >= 700.dp || (maxWidth >= 560.dp && maxHeight < 460.dp)
        val items = if (scheduleAvailable) destinations else destinations.filterNot { it.tab == UnUTab.SCHEDULE }
        Row(Modifier.fillMaxSize()) {
            if (rail) {
                NavigationRail(containerColor = MaterialTheme.colorScheme.surfaceContainerLow) {
                    Column(Modifier.verticalScroll(rememberScrollState())) {
                        for (item in items) {
                            val active = item.tab == selectedTab
                            NavigationRailItem(
                                selected = active,
                                onClick = { onSelectTab(item.tab) },
                                icon = { item.Glyph(active) },
                                label = { item.Label(active) },
                            )
                        }
                    }
                }
            }
            Scaffold(
                modifier = Modifier.weight(1f),
                bottomBar = {
                    if (!rail) NavigationBar(containerColor = MaterialTheme.colorScheme.surfaceContainerLow) {
                        for (item in items) {
                        val active = item.tab == selectedTab
                        NavigationBarItem(
                            selected = active,
                            onClick = { onSelectTab(item.tab) },
                            icon = { item.Glyph(active) },
                            label = { item.Label(active) },
                        )
                    }
                    }
                },
                content = content,
            )
        }
    }
}

@Composable
private fun Destination.Glyph(active: Boolean) {
    Icon(if (active) selectedIcon else icon, contentDescription = null)
}

@Composable
private fun Destination.Label(active: Boolean) {
    Text(title, fontWeight = if (active) FontWeight.SemiBold else FontWeight.Normal)
}
