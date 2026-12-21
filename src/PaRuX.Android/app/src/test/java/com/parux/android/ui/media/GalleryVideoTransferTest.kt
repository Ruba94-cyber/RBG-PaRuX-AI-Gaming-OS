package com.parux.android.ui.media

import okhttp3.Interceptor
import okhttp3.Dns
import java.net.InetAddress
import okhttp3.OkHttpClient
import okhttp3.Protocol
import okhttp3.Request
import okhttp3.Response
import okhttp3.ResponseBody.Companion.toResponseBody
import org.junit.Assert.*
import org.junit.Test

class GalleryVideoTransferTest {
    @Test fun retiredBeforeRoutingDoesNotEnterTheExistingRouteOrOtherDispatcher() {
        val rig = Rig()
        rig.visit.foregroundChanged(false)
        assertThrows(StaleMediaOwner::class.java) { rig.transfer.http.newCall(rig.request).execute().close() }
        assertEquals(0,rig.routed)
        assertEquals(0,rig.wire)
        assertNotSame(rig.parent.dispatcher, rig.transfer.http.dispatcher)
    }

    @Test fun retirementBetweenRouterAndWireDeniesEvenAnAlreadyStartedOldCall() {
        val rig = Rig()
        rig.beforeWire = { rig.visit.foregroundChanged(false) }
        assertThrows(StaleMediaOwner::class.java) { rig.transfer.http.newCall(rig.request).execute().close() }
        assertEquals(1,rig.routed)
        assertEquals(0,rig.wire)
    }

    @Test fun explicitNewAttemptUsesTheSamePairedOwnerAndNeverReactivatesTheOldOne() {
        val rig = Rig()
        rig.transfer.http.newCall(rig.request).execute().use { assertEquals(200,it.code) }
        val old = rig.transfer
        rig.visit.foregroundChanged(false)
        old.retire()
        rig.visit.foregroundChanged(true)
        assertNull(rig.visit.snapshot().attempt)
        assertTrue(rig.visit.resumeOrRetry())
        rig.transfer = GalleryVideoTransfer(rig.transport,rig.visit.snapshot().attempt!!)
        assertThrows(StaleMediaOwner::class.java) { old.http.newCall(rig.request).execute().close() }
        rig.transfer.http.newCall(rig.request).execute().use { assertEquals(200,it.code) }
        assertEquals(2,rig.routed)
        assertEquals(2,rig.wire)
    }

    private class Rig {
        val visit=GalleryVideoVisit { true }.apply { open(true) }
        var routed=0
        var wire=0
        var beforeWire: () -> Unit = {}
        lateinit var transfer: GalleryVideoTransfer
        val parent=OkHttpClient.Builder()
            .dns(object : Dns { override fun lookup(hostname: String): List<InetAddress> = error("No DNS in this fixture.") })
            .addInterceptor { chain ->
                routed++
                beforeWire()
                // Exercise the real network guard using a local forwarding
                // chain whose terminal response cannot perform any network I/O.
                transfer.http.networkInterceptors.first().intercept(object : Interceptor.Chain by chain {
                    override fun proceed(request: Request): Response {
                        wire++
                        return Response.Builder().request(request).protocol(Protocol.HTTP_1_1)
                            .code(200).message("fixture").body("inert".toResponseBody()).build()
                    }
                })
            }.build()
        val transport=OwnedMediaTransport("https://example.invalid",parent) { true }
        val request=Request.Builder().url(transport.url("11111111111111111111111111111111")).build()
        init { transfer = GalleryVideoTransfer(transport,visit.snapshot().attempt!!) }
    }
}
