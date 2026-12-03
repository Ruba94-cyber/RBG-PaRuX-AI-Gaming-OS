package com.parux.android.ui.chat

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/** One observer owned by the Chat view model. Calls and callbacks are confined to its UI scope. */
internal class ChatCoreHealthRefresh<Client : Any>(
    private val scope: CoroutineScope,
    private val currentClient: () -> Client?,
    private val resetStatus: (Client?) -> Unit,
    private val readGaming: suspend (Client) -> Boolean,
    private val readProfile: suspend (Client) -> String,
    private val commitGaming: (Boolean) -> Unit,
    private val stopVoiceForGaming: () -> Unit,
    private val commitProfile: (String) -> Unit,
) {
    private var active: Job? = null
    private var generation = 0L

    fun replace(client: Client?): Job? {
        if (currentClient() !== client) return null
        val refresh = ++generation
        active?.cancel()
        resetStatus(client)
        active = client?.let {
            scope.launch {
                fun isCurrent() = isActive && generation == refresh && currentClient() === client
                if (!isCurrent()) return@launch
                val gaming = try {
                    readGaming(client)
                } catch (e: CancellationException) {
                    throw e
                } catch (_: Exception) {
                    null // A failed read is not proof that Gaming is off.
                }
                if (!isCurrent()) return@launch
                if (gaming != null) {
                    commitGaming(gaming)
                    if (gaming && isCurrent()) stopVoiceForGaming()
                }

                if (!isCurrent()) return@launch
                val profile = try {
                    readProfile(client)
                } catch (e: CancellationException) {
                    throw e
                } catch (_: Exception) {
                    return@launch
                }
                if (isCurrent()) commitProfile(profile)
            }
        }
        return active
    }
}
