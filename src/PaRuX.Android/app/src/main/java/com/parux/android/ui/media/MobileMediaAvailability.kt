package com.parux.android.ui.media

import androidx.annotation.StringRes
import com.parux.android.R

/** A missing hint on an older desktop Core is not evidence its result is unavailable. */
internal enum class MobileMediaAvailability(@StringRes val message: Int?) {
    TRY_ON_DEMAND(null),
    DESKTOP_ONLY(R.string.media_result_desktop_only),
    UNAVAILABLE(R.string.media_result_no_longer_available);

    companion object {
        fun forStatus(status: String, hint: String?): MobileMediaAvailability = when {
            status != "completed" -> TRY_ON_DEMAND
            hint == "desktop-only" -> DESKTOP_ONLY
            hint == "unavailable" -> UNAVAILABLE
            else -> TRY_ON_DEMAND
        }
    }
}
