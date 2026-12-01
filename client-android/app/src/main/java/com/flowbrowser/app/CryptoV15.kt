package com.flowbrowser.app

import org.bouncycastle.crypto.params.Ed25519PrivateKeyParameters
import org.bouncycastle.crypto.params.Ed25519PublicKeyParameters
import org.bouncycastle.crypto.params.X25519PrivateKeyParameters
import org.bouncycastle.crypto.params.X25519PublicKeyParameters
import org.bouncycastle.crypto.agreement.X25519Agreement
import org.bouncycastle.crypto.signers.Ed25519Signer
import org.json.JSONObject
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Flow v17 client crypto — Kotlin port of server/cryptoEnvelope.js + server/deviceKeys.js,
 * verified byte-for-byte against the Node server and the Windows EXE.
 *   envelope: JSON -> base64 -> base91 -> base122 -> AES-256-GCM, wire = base64url {v,n,c}
 *   envelope key: SHA256( X25519(devPriv, serverStaticPub) || "flow-env-v15" )
 *   signature: Ed25519 over "v17|deviceId|METHOD|fullPath|ts|sha256(wireBody.c)"
 */
object CryptoV15 {
    private const val ENV_LABEL = "flow-env-v15"
    private val rng = SecureRandom()

    // ---- base64 / base64url ----
    fun b64urlEncode(b: ByteArray): String =
        Base64.getUrlEncoder().withoutPadding().encodeToString(b)
    fun b64urlDecode(s: String): ByteArray =
        Base64.getUrlDecoder().decode(s.trim())
    private fun b64Encode(b: ByteArray): String = Base64.getEncoder().encodeToString(b)
    private fun b64Decode(s: String): ByteArray = Base64.getDecoder().decode(s)

    private fun latin1Bytes(s: String): ByteArray {
        val b = ByteArray(s.length)
        for (i in s.indices) b[i] = (s[i].code and 0xff).toByte()
        return b
    }
    private fun latin1Str(b: ByteArray): String {
        val sb = StringBuilder(b.size)
        for (x in b) sb.append((x.toInt() and 0xff).toChar())
        return sb.toString()
    }

    // ---- basE91 ----
    private const val B91 =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789" +
        "!#\$%&()*+,./:;<=>?@[]^_`{|}~\""
    private val B91DEC = IntArray(256) { -1 }.also { for (i in B91.indices) it[B91[i].code] = i }

    fun base91Encode(data: ByteArray): String {
        var b = 0; var n = 0; val sb = StringBuilder()
        for (byte in data) {
            b = b or ((byte.toInt() and 0xff) shl n); n += 8
            if (n > 13) {
                var v = b and 8191
                if (v > 88) { b = b shr 13; n -= 13 } else { v = b and 16383; b = b shr 14; n -= 14 }
                sb.append(B91[v % 91]); sb.append(B91[v / 91])
            }
        }
        if (n != 0) { sb.append(B91[b % 91]); if (n > 7 || b > 90) sb.append(B91[b / 91]) }
        return sb.toString()
    }
    fun base91Decode(str: String): ByteArray {
        var v = -1; var b = 0; var n = 0; val out = ArrayList<Byte>()
        for (ch in str) {
            if (ch.code > 255) continue; val c = B91DEC[ch.code]; if (c == -1) continue
            if (v < 0) { v = c } else {
                v += c * 91; b = b or (v shl n); n += if ((v and 8191) > 88) 13 else 14
                do { out.add((b and 255).toByte()); b = b shr 8; n -= 8 } while (n > 7)
                v = -1
            }
        }
        if (v >= 0) out.add(((b or (v shl n)) and 255).toByte())
        return out.toByteArray()
    }

    // ---- base122 (7-bit -> safe code point packer, bounded accumulator) ----
    private val B122 = buildString {
        for (c in 33..126) append(c.toChar())
        var c = 161; while (length < 128) { append(c.toChar()); c++ }
    }
    private val B122DEC = HashMap<Char, Int>().also { for (i in B122.indices) it[B122[i]] = i }

    fun base122Encode(buf: ByteArray): String {
        val sb = StringBuilder(); var acc = 0; var nbits = 0; var total = 0
        for (by in buf) {
            acc = (acc shl 8) or (by.toInt() and 0xff); nbits += 8
            while (nbits >= 7) { nbits -= 7; sb.append(B122[(acc shr nbits) and 0x7f]); total += 7 }
            acc = acc and ((1 shl nbits) - 1)
        }
        if (nbits > 0) { sb.append(B122[(acc shl (7 - nbits)) and 0x7f]); total += 7 }
        val pad = total - buf.size * 8
        return B122[pad].toString() + sb.toString()
    }
    fun base122Decode(str: String): ByteArray {
        if (str.isEmpty()) return ByteArray(0)
        var acc = 0; var nbits = 0; val out = ArrayList<Byte>()
        for (i in 1 until str.length) {
            val v = B122DEC[str[i]] ?: continue
            acc = (acc shl 7) or v; nbits += 7
            while (nbits >= 8) { nbits -= 8; out.add(((acc shr nbits) and 0xff).toByte()) }
            acc = acc and ((1 shl nbits) - 1)
        }
        return out.toByteArray()
    }

    // ---- AES-256-GCM envelope ----
    fun sealJson(json: String, aesKey: ByteArray): JSONObject {
        val s64 = b64Encode(json.toByteArray(Charsets.UTF_8))
        val s91 = base91Encode(latin1Bytes(s64))
        val s122 = base122Encode(latin1Bytes(s91))
        val plain = s122.toByteArray(Charsets.UTF_8)
        val nonce = ByteArray(12).also { rng.nextBytes(it) }
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(aesKey, "AES"), GCMParameterSpec(128, nonce))
        val blob = cipher.doFinal(plain) // ciphertext || 16-byte tag
        return JSONObject().put("v", 17).put("n", b64urlEncode(nonce)).put("c", b64urlEncode(blob))
    }
    fun sealObject(obj: JSONObject, aesKey: ByteArray): JSONObject = sealJson(obj.toString(), aesKey)

    fun openToJson(env: JSONObject, aesKey: ByteArray): String {
        val nonce = b64urlDecode(env.getString("n"))
        val blob = b64urlDecode(env.getString("c"))
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(aesKey, "AES"), GCMParameterSpec(128, nonce))
        val plain = cipher.doFinal(blob)
        val s122 = String(plain, Charsets.UTF_8)
        val s91 = latin1Str(base122Decode(s122))
        val s64 = latin1Str(base91Decode(s91))
        return String(b64Decode(s64), Charsets.UTF_8)
    }

    // ---- X25519 / Ed25519 ----
    fun deriveEnvelopeKey(devPrivRaw: ByteArray, serverStaticPubRaw: ByteArray): ByteArray {
        val priv = X25519PrivateKeyParameters(devPrivRaw, 0)
        val pub = X25519PublicKeyParameters(serverStaticPubRaw, 0)
        val agree = X25519Agreement(); agree.init(priv)
        val shared = ByteArray(agree.agreementSize)
        agree.calculateAgreement(pub, shared, 0)
        val sha = MessageDigest.getInstance("SHA-256")
        sha.update(shared); sha.update(ENV_LABEL.toByteArray(Charsets.US_ASCII))
        return sha.digest()
    }

    fun signEd25519(seedRaw: ByteArray, message: String): String {
        val priv = Ed25519PrivateKeyParameters(seedRaw, 0)
        val signer = Ed25519Signer(); signer.init(true, priv)
        val m = message.toByteArray(Charsets.UTF_8); signer.update(m, 0, m.size)
        return b64urlEncode(signer.generateSignature())
    }

    fun sha256B64url(s: String): String =
        b64urlEncode(MessageDigest.getInstance("SHA-256").digest(s.toByteArray(Charsets.UTF_8)))

    /** @return Pair(privRaw32, pubRaw32) */
    fun generateX25519(): Pair<ByteArray, ByteArray> {
        val priv = X25519PrivateKeyParameters(rng)
        return Pair(priv.encoded, priv.generatePublicKey().encoded)
    }
    /** @return Pair(seedRaw32, pubRaw32) */
    fun generateEd25519(): Pair<ByteArray, ByteArray> {
        val priv = Ed25519PrivateKeyParameters(rng)
        return Pair(priv.encoded, priv.generatePublicKey().encoded)
    }
    fun x25519PubFromPriv(privRaw: ByteArray): ByteArray =
        X25519PrivateKeyParameters(privRaw, 0).generatePublicKey().encoded
    fun ed25519PubFromSeed(seedRaw: ByteArray): ByteArray =
        Ed25519PrivateKeyParameters(seedRaw, 0).generatePublicKey().encoded

    fun hex(b: ByteArray): String = b.joinToString("") { "%02x".format(it) }
    fun unhex(h: String): ByteArray = ByteArray(h.length / 2) { ((h[it * 2].digitToInt(16) shl 4) or h[it * 2 + 1].digitToInt(16)).toByte() }
}
