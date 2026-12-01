package com.flowbrowser.app

import android.content.Context
import android.os.Debug
import androidx.security.crypto.EncryptedSharedPreferences
import androidx.security.crypto.MasterKey
import org.json.JSONObject
import java.io.File
import java.security.SecureRandom

/**
 * Flow v17 per-device identity for Android.
 *  - Generates Ed25519 (sign) + X25519 (envelope) keys on first run.
 *  - Private keys stored in EncryptedSharedPreferences (Android Keystore-backed), never sent.
 *  - Only PUBLIC keys are sent, ECIES-sealed to the server static key, during registration.
 *  - Produces signed+enveloped request material and opens enveloped responses.
 */
class DeviceIdentityV15(context: Context) {

    companion object {
        // Server static X25519 PUBLIC key (private provisioned to the server via env).
        private const val SERVER_STATIC_PUB_B64URL = "auqCa5JiKBBI1OEWxIL39QteBxtzMF8-3bypJmvZg0I"
        const val APP_VERSION = "3.0.0"
        const val CLIENT = "android/$APP_VERSION"
        private const val SIG_PREFIX = "v17"
        @Volatile private var serverOffsetMs: Long = 0L
        fun setServerTime(serverMs: Long) {
            if (serverMs > 0) serverOffsetMs = serverMs - System.currentTimeMillis()
        }
    }

    private val appCtx = context.applicationContext
    private val serverStaticPub: ByteArray = CryptoV15.b64urlDecode(SERVER_STATIC_PUB_B64URL)

    private val prefs by lazy {
        val masterKey = MasterKey.Builder(appCtx)
            .setKeyScheme(MasterKey.KeyScheme.AES256_GCM)
            .build()
        EncryptedSharedPreferences.create(
            appCtx, "flow_dev15", masterKey,
            EncryptedSharedPreferences.PrefKeyEncryptionScheme.AES256_SIV,
            EncryptedSharedPreferences.PrefValueEncryptionScheme.AES256_GCM
        )
    }

    private fun ensure(): Triple<String, ByteArray, ByteArray> {
        synchronized(this) {
            var deviceId = prefs.getString("deviceId", null)
            var envHex = prefs.getString("envPrivHex", null)
            var signHex = prefs.getString("signSeedHex", null)
            if (deviceId == null || envHex == null || signHex == null) {
                val (envPriv, _) = CryptoV15.generateX25519()
                val (signSeed, _) = CryptoV15.generateEd25519()
                val rnd = ByteArray(8).also { SecureRandom().nextBytes(it) }
                deviceId = "android-" + CryptoV15.hex(rnd) + java.util.UUID.randomUUID().toString().replace("-", "").take(16)
                envHex = CryptoV15.hex(envPriv)
                signHex = CryptoV15.hex(signSeed)
                prefs.edit().putString("deviceId", deviceId)
                    .putString("envPrivHex", envHex)
                    .putString("signSeedHex", signHex)
                    .putBoolean("registered", false).apply()
            }
            return Triple(deviceId, CryptoV15.unhex(envHex), CryptoV15.unhex(signHex))
        }
    }

    private fun nowMs(): Long = System.currentTimeMillis() + serverOffsetMs

    /** {registered, deviceId, client} */
    fun status(): String {
        val (deviceId, _, _) = ensure()
        return JSONObject()
            .put("registered", prefs.getBoolean("registered", false))
            .put("deviceId", deviceId)
            .put("client", CLIENT)
            .toString()
    }

    /** Registration payload { eph, env } — ECIES-sealed public keys to the server static key. */
    fun prepareRegister(username: String, password: String): String {
        val (deviceId, envPriv, signSeed) = ensure()
        val envPub = CryptoV15.x25519PubFromPriv(envPriv)
        val signPub = CryptoV15.ed25519PubFromSeed(signSeed)
        val payload = JSONObject()
            .put("username", username)
            .put("password", password)
            .put("deviceId", deviceId)
            .put("envPub", CryptoV15.b64urlEncode(envPub))
            .put("signPub", CryptoV15.b64urlEncode(signPub))
        val (ephPriv, ephPub) = CryptoV15.generateX25519()
        val eciesKey = CryptoV15.deriveEnvelopeKey(ephPriv, serverStaticPub)
        val env = CryptoV15.sealObject(payload, eciesKey)
        return JSONObject().put("eph", CryptoV15.b64urlEncode(ephPub)).put("env", env).toString()
    }

    fun markRegistered() {
        prefs.edit().putBoolean("registered", true).apply()
    }

    /** Signed + enveloped request material: { headers, body }. */
    fun prepare(path: String, method: String, bodyJson: String?): String {
        val (deviceId, envPriv, signSeed) = ensure()
        val envKey = CryptoV15.deriveEnvelopeKey(envPriv, serverStaticPub)
        var env: JSONObject? = null
        var wireHash = ""
        if (!bodyJson.isNullOrBlank() && bodyJson != "null") {
            env = CryptoV15.sealJson(bodyJson, envKey)
            wireHash = CryptoV15.sha256B64url(env.getString("c"))
        }
        val ts = nowMs()
        val m = (method.ifBlank { "POST" }).uppercase()
        val message = "$SIG_PREFIX|$deviceId|$m|$path|$ts|$wireHash"
        val sig = CryptoV15.signEd25519(signSeed, message)
        val headers = JSONObject()
            .put("x-flow-client", CLIENT)
            .put("x-flow-device-id", deviceId)
            .put("x-flow-ts", ts.toString())
            .put("x-flow-signature", sig)
        val out = JSONObject().put("headers", headers)
        if (env != null) out.put("body", env) else out.put("body", JSONObject.NULL)
        return out.toString()
    }

    /** Open an enveloped response; returns plaintext JSON (or input unchanged if not enveloped). */
    fun open(responseText: String?): String {
        if (responseText.isNullOrBlank()) return responseText ?: ""
        return try {
            val root = JSONObject(responseText)
            if (!root.has("c") || !root.has("n")) return responseText
            val (_, envPriv, _) = ensure()
            val envKey = CryptoV15.deriveEnvelopeKey(envPriv, serverStaticPub)
            CryptoV15.openToJson(root, envKey)
        } catch (e: Exception) {
            responseText
        }
    }

    /** Debugger / instrumentation detection. Returns tool name, or "" when clean. */
    fun antiDebugScan(): String {
        try {
            if (Debug.isDebuggerConnected() || Debug.waitingForDebugger()) return "debugger"
            // Frida / common instrumentation artifacts
            val fridaFiles = arrayOf(
                "/data/local/tmp/frida-server", "/data/local/tmp/re.frida.server",
                "/data/local/tmp/frida-gadget"
            )
            for (f in fridaFiles) if (File(f).exists()) return "frida"
            try {
                val maps = File("/proc/self/maps")
                if (maps.exists()) {
                    val txt = maps.readText()
                    if (txt.contains("frida", true) || txt.contains("gum-js-loop") ||
                        txt.contains("xposed", true) || txt.contains("substrate", true)) return "instrumentation"
                }
            } catch (_: Exception) {}
            // Xposed
            try { Class.forName("de.robv.android.xposed.XposedBridge"); return "xposed" } catch (_: Throwable) {}
        } catch (_: Exception) { /* never crash over a scan */ }
        return ""
    }
}
