package com.parux.android.ui.jobs

import com.parux.android.core.network.EndpointRouter.Route
import com.parux.android.core.network.PaRuXApi
import com.parux.android.core.network.PaRuXHttpClient.AuthenticatedClient
import okhttp3.OkHttpClient
import org.junit.Assert.*
import org.junit.Test
import retrofit2.Retrofit

class JobsQueueSourceTest {
    @Test fun healthyPollKeepsExactSourceKeyWhileReplacementAndRouteChangeRetireIt() {
        val client = AuthenticatedClient(OkHttpClient(),
            Retrofit.Builder().baseUrl("https://fixture.invalid/").build().create(PaRuXApi::class.java),
            "https://fixture.invalid/", "inert-fixture")
        val first = JobsQueueSource.forSnapshot(null, client, Route.LAN)
        val refreshed = JobsQueueSource.forSnapshot(first, client, Route.LAN)
        assertSame(first, refreshed)
        val tunnel = JobsQueueSource.forSnapshot(first, client, Route.TUNNEL)
        assertNotSame(first, tunnel)
        assertFalse(tunnel.isFor(client, Route.LAN))
        val replacement = client.copy()
        assertNotSame(client, replacement)
        assertEquals(client.endpoint, replacement.endpoint)
        assertSame(client.okHttp, replacement.okHttp)
        assertSame(client.api, replacement.api)
        assertNotSame(tunnel, JobsQueueSource.forSnapshot(tunnel, replacement, Route.TUNNEL))
        assertFalse(tunnel.isFor(replacement))
    }
}
