package com.flowbrowser.app

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Validates the Kotlin v17 crypto against the SAME cross-language vectors the Node server and the
 * Windows EXE passed. If this passes, the APK interoperates with the server byte-for-byte.
 * Run: gradlew :app:testDebugUnitTest
 */
class CryptoV15Test {
    private fun vectors(): JSONObject {
        val s = javaClass.classLoader!!.getResourceAsStream("v15-vectors.json")!!
            .readBytes().toString(Charsets.UTF_8)
        return JSONObject(s)
    }
    private fun hex(h: String) = CryptoV15.unhex(h)

    @Test fun codecsMatchNode() {
        val arr = vectors().getJSONArray("codec")
        for (i in 0 until arr.length()) {
            val c = arr.getJSONObject(i)
            val input = c.getString("inputUtf8")
            val buf = input.toByteArray(Charsets.UTF_8)
            assertEquals("base91 $input", c.getString("base91"), CryptoV15.base91Encode(buf))
            assertEquals("base122 $input", c.getString("base122"), CryptoV15.base122Encode(buf))
            assertEquals("base91 rt", input, String(CryptoV15.base91Decode(CryptoV15.base91Encode(buf)), Charsets.UTF_8))
            assertEquals("base122 rt", input, String(CryptoV15.base122Decode(CryptoV15.base122Encode(buf)), Charsets.UTF_8))
        }
    }

    @Test fun opensNodeSealedBody() {
        val v = vectors()
        val key = hex(v.getString("aesKeyHex"))
        val env = v.getJSONObject("envelope").getJSONObject("sealed")
        val expected = v.getJSONObject("envelope").getString("expectedJson")
        assertEquals(expected, CryptoV15.openToJson(env, key))
    }

    @Test fun envelopeKeyMatchesNode() {
        val x = vectors().getJSONObject("x25519")
        val devPriv = hex(x.getString("devicePrivRawHex"))
        val srvPub = CryptoV15.b64urlDecode(x.getString("serverStaticPubRawB64url"))
        assertEquals(x.getString("expectedEnvKeyHex"), CryptoV15.hex(CryptoV15.deriveEnvelopeKey(devPriv, srvPub)))
    }

    @Test fun ed25519SignatureMatchesNode() {
        val e = vectors().getJSONObject("ed25519")
        val seed = hex(e.getString("seedHex"))
        val msg = e.getString("message")
        assertEquals(e.getString("expectedSignatureB64url"), CryptoV15.signEd25519(seed, msg))
    }

    @Test fun csharpStyleRoundTrip() {
        val key = hex(vectors().getString("aesKeyHex"))
        val obj = JSONObject().put("stage", "password").put("n", 7)
        val env = CryptoV15.sealObject(obj, key)
        val back = JSONObject(CryptoV15.openToJson(env, key))
        assertEquals("password", back.getString("stage"))
        assertTrue(env.getString("c").isNotEmpty())
    }
}
