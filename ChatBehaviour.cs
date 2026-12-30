using System;
using Il2CppInterop.Runtime.Attributes;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using EHS.Steam;
using Steamworks;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.UI;

namespace TextChat
{
    /// <summary>
    /// Text Chat for Flipping is Hard.
    ///
    /// Transport: Steam lobby *member data*. Every player writes their last few chat messages into their own
    /// member-data key; everybody else polls those keys a few times a second. This needs no FishNet codegen and
    /// no Steam callbacks (Callback&lt;LobbyChatMsg_t&gt; isn't compiled into the game's IL2CPP binary).
    /// Players without the mod never see the messages (but they still show up in Joined / Left lines).
    ///
    /// This file: lobby + networking + typing logic. See ChatBehaviour.Ui.cs (canvas, layout, mouse) and
    /// ChatBehaviour.Commands.cs (/commands).
    /// </summary>
    public partial class ChatBehaviour : MonoBehaviour
    {
        public ChatBehaviour(IntPtr ptr) : base(ptr) { }

        // ---------- networking constants ----------
        private const string KeyName = "tc_name";
        private const string KeyMsgs = "tc_msgs";
        private const string KeyVer = "tc_ver";
        private const string PayloadTag = "v1";
        private const string ActionMark = "\u0001";   // first char of a /me message
        private const int RingSize = 6;
        private const int MaxPayloadBytes = 3000;
        private const int MaxEntriesPerPayload = 8;
        private const float PollInterval = 0.25f;
        private const float SendCooldown = 3f;
        private const int RecvBurst = 6;          // max messages accepted from one player...
        private const float RecvWindow = 3f;      // ...per this many seconds

        // ---------- lobby / steam state ----------
        private SteamManager steam;
        private float nextSteamLookup;
        private ulong currentLobby;
        private CSteamID lobbySteam;
        private ulong selfId;
        private float nextPoll;
        private string selfName = "Player";
        private long lastSentSeq;
        private float nextSendAllowed;
        private float nextCooldownNotice;
        private bool warnedNewProtocol;
        private float nextVersionCheck;
        private readonly Queue<string> sendQueue = new Queue<string>();
        private readonly Dictionary<ulong, long> lastSeq = new Dictionary<ulong, long>();
        // FIFO by construction: oldest at the front, trim = Dequeue. (A List with RemoveAt(0)
        // shifted the whole array on every trim.)
        private readonly Queue<KeyValuePair<long, string>> ring = new Queue<KeyValuePair<long, string>>();
        private readonly HashSet<ulong> initialMembers = new HashSet<ulong>();
        private readonly Dictionary<ulong, string> members = new Dictionary<ulong, string>();   // other players -> name
        private readonly Dictionary<ulong, string> versions = new Dictionary<ulong, string>();  // other players -> Text Chat version
        private readonly Dictionary<ulong, int> missing = new Dictionary<ulong, int>();
        private readonly Dictionary<ulong, float> pendingJoin = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, (float start, int count)> recv = new Dictionary<ulong, (float start, int count)>();
        private bool snapshotDone;
        private StreamLinker streams;
        private readonly Dictionary<string, Sprite> emoteSprites = new Dictionary<string, Sprite>();  // loaded Twitch emote images (id -> sprite)
        private readonly Dictionary<string, EmoteAnim> emoteAnims = new Dictionary<string, EmoteAnim>();  // animated emotes: pixels swapped each frame

        // ---------- typing state ----------
        private bool typing;
        private int openedFrame;
        private string openDisplay = "";
        private bool openedWithSlash;
        private int focusTries;
        private int refocusAtFrame;
        private int unblockAtFrame;
        private CursorLockMode savedLock;
        private bool savedVisible;
        private readonly List<InputAction> blocked = new List<InputAction>();
        private readonly HashSet<string> loggedErrors = new HashSet<string>();

        // ---------- tab completion state ----------
        private CmdContext cmdCtx;
        private SuggestResult sugResult;
        private string sugText = "";
        private int sugCaret;
        private int selected;
        private bool popupDirty;
        private int navRestoreCaret = -1;
        private bool cycling;
        private List<Suggestion> cycleItems;
        private int cycleIndex, cycleStart, cycleEnd;
        private string lastAppliedText = "";
        private bool arrowPicked;     // the highlighted suggestion was chosen with Up/Down
        private readonly KeyRepeat repUp = new KeyRepeat(), repDown = new KeyRepeat(), repTab = new KeyRepeat();

        // ---------- key lookup ----------
        private readonly Dictionary<string, ButtonControl> keyCache = new Dictionary<string, ButtonControl>();
        private IntPtr keyCacheOwner;

        // =====================================================================
        //  Unity messages
        // =====================================================================

        public void Update()
        {
            InputGuard.OwnCode = true;     // our own key / mouse reads must not be hidden by the input guard
            try { Tick(); }
            catch (Exception e) { LogOnce("Tick", e); }
            finally
            {
                PublishTypingFlag();
                InputGuard.OwnCode = false;
            }
        }

        // Other mods (e.g. a trainer with hotkeys) can ask "is the player typing in chat?" without referencing this
        // plugin: the answer lives in AppDomain data under the key "TextChat.IsTyping" (a bool). It stays true for a
        // couple of frames after the chat closes so the Enter / Esc that closed it isn't seen as a hotkey either.
        // (Mods that don't know about this are handled by InputGuard, which hides input from them while you type.)
        public const string TypingFlagKey = "TextChat.IsTyping";
        private bool lastPublishedTyping;
        private float nextModuleCheck;

        [HideFromIl2Cpp]
        private void PublishTypingFlag()
        {
            bool active = typing || unblockAtFrame > 0;

            // ---- what the input guard hides from other mods this frame ----
            InputGuard.Active = active;
            bool mouseBlock = false;
            if (typing)
            {
                mouseBlock = selecting || draggingBar || draggingInputBar || dialogOpen;
                if (!mouseBlock)
                {
                    try
                    {
                        var mouse = Mouse.current;
                        if (mouse != null && uiBuilt)
                        {
                            PanelScreenRect(out float l, out float b, out float r, out float t);
                            Vector2 mp = mouse.position.ReadValue();
                            mouseBlock = mp.x >= l && mp.x <= r && mp.y >= b && mp.y <= t;   // pointer over the chat
                        }
                    }
                    catch { }
                }
            }
            InputGuard.MouseBlock = mouseBlock;

            if (Time.unscaledTime >= nextModuleCheck)
            {
                nextModuleCheck = Time.unscaledTime + 1f;
                InputGuard.Sweep();
                try
                {
                    var es = EventSystem.current;
                    var module = es != null ? es.currentInputModule : null;
                    InputGuard.LegacyUiModule = module != null && module.GetType().Name.IndexOf("Standalone", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                catch { }
            }

            // ---- shared value for mods that choose to look at it ----
            if (active == lastPublishedTyping) return;
            lastPublishedTyping = active;
            try { AppDomain.CurrentDomain.SetData(TypingFlagKey, active); } catch { }
        }

        public void LateUpdate()
        {
            InputGuard.OwnCode = true;
            try
            {
                if (!uiBuilt || !uiVisible) return;

                // Smooth wheel scrolling: both surfaces' damped values ease toward their wheel
                // targets (frame-rate independent). Drags and open/close/clear resets write the
                // value AND the target in the same frame, so they stay instant 1:1.
                scroll = DampTo(scroll, targetScroll, 0.06f, Time.unscaledDeltaTime);
                inputScroll = DampTo(inputScroll, targetInputScroll, 0.06f, Time.unscaledDeltaTime);
                inputScrollX = DampTo(inputScrollX, targetInputScrollX, 0.06f, Time.unscaledDeltaTime);

                if (typing && input != null)
                {
                    ForceCursor(); // the game may re-lock the cursor in its own LateUpdate

                    if (Time.frameCount - openedFrame <= 3) RemoveLeakedOpenChar();

                    HandleCopy();
                    HandleWordDelete();
                    UpdateCount(); // keeps the Discord-style char counter in sync (typing, send, clear, prefill)
                    ApplyMultiLine(); // live MultiLineInput: line type/limit + scroll zero, before the layout passes
                    UpdateInputHeight(); // grows / shrinks the bar with the text (Discord-style), after the counter layout
                    UpdateCaret(); // our own caret bar (built-in TMP caret is disabled — drifts mid-line)
                    UpdateSelection(); // our own selection rects (native quads hidden — selectionColor alpha 0)
                    UpdateInputScroll(); // sizes the text/ghost nodes to the full text and scrolls them under the window

                    if (navRestoreCaret >= 0)
                    {
                        // Up/Down moved the text caret; we only wanted them to pick a suggestion.
                        input.caretPosition = Mathf.Min(navRestoreCaret, (input.text ?? "").Length);
                        navRestoreCaret = -1;
                    }
                }

                UpdatePanelPosition();
                LayoutLines();
                UpdateSuggestUi();
            }
            catch (Exception e) { LogOnce("LateUpdate", e); }
            finally { InputGuard.OwnCode = false; }
        }

        // Exponential ease toward `target` (Unity Mathf.Damp is absent from this IL2CPP export):
        // target + (current-target)*e^(-dt/smoothTime). Frame-rate independent; ~63% closed after
        // smoothTime seconds. No-op when current already equals target or dt is 0.
        [HideFromIl2Cpp]
        private static float DampTo(float current, float target, float smoothTime, float dt)
        {
            if (dt <= 0f || current == target) return current;
            return target + (current - target) * Mathf.Exp(-dt / smoothTime);
        }

        public void OnDestroy()
        {
            try { UnblockGameInput(); } catch { }
            try { AppDomain.CurrentDomain.SetData(TypingFlagKey, false); } catch { }
            InputGuard.Active = false;
            InputGuard.MouseBlock = false;
            try { if (streams != null) streams.Stop(); } catch { }
            TtsHook.Player.Cancel();
            DisposeEmoteGraphics();                    // release the emote textures + sprites we created
            try { EmoteLoader.Shutdown(); } catch { }  // stop the worker writing the cache we are about to delete
            try { EmoteLoader.WipeCache(); } catch { }  // don't leave the emote disk cache behind
        }

        // Release the Unity objects created for emotes: the animated emotes' textures (emoteAnims) and every
        // sprite (emoteSprites). OnDestroy runs on the main thread, so DestroyImmediate is the right call.
        [HideFromIl2Cpp]
        private void DisposeEmoteGraphics()
        {
            foreach (var kv in emoteAnims)
            {
                var a = kv.Value;
                try { if (a != null && a.Tex != null) UnityEngine.Object.DestroyImmediate(a.Tex); } catch { }
            }
            emoteAnims.Clear();
            foreach (var kv in emoteSprites)
            {
                try { if (kv.Value != null) UnityEngine.Object.DestroyImmediate(kv.Value); } catch { }
            }
            emoteSprites.Clear();
        }

        // The key that opened the chat can leak into the box as a character event; remove it.
        // Only runs within 3 frames of OpenChat, and the input is not focusable yet (EnsureFocus
        // defers its first attempt to frame 3) - so in that window the box can only hold the
        // prefill plus leaked key chars, and the narrow exact matches below can't eat user typing.
        [HideFromIl2Cpp]
        private void RemoveLeakedOpenChar()
        {
            string t = input.text ?? "";
            if (openedWithSlash)
            {
                if (t == "//") SetInput("/", 1);
            }
            else if (t.Length == 1 && openDisplay.Length > 0)
            {
                // Letters/digits leak as their own char (T -> "t"). Non-letter keys leak a symbol
                // (Space -> " ", Comma -> ",") whose display name is multi-char, so match that way.
                bool isLeak = string.Equals(t, openDisplay, StringComparison.OrdinalIgnoreCase)
                    || (!char.IsLetterOrDigit(t[0]) && openDisplay.Length > 1);
                if (isLeak) SetInput("", 0);
            }
        }

        // =====================================================================
        //  Main tick
        // =====================================================================

        [HideFromIl2Cpp]
        private void Tick()
        {
            bool inLobby = RefreshLobby();

            // Give the game's controls back a couple of frames after chat closed (runs even when we just left the lobby).
            if (unblockAtFrame > 0 && Time.frameCount >= unblockAtFrame)
            {
                UnblockGameInput();
                unblockAtFrame = 0;
            }

            if (!inLobby)
            {
                if (typing)
                {
                    CloseChat();
                    UnblockGameInput();   // no lobby any more: don't wait
                    unblockAtFrame = 0;
                }
                SetVisible(false);
                if (streams != null) streams.Tick(false, e => { });
                TtsHook.Player.Cancel();
                return;
            }

            EnsureUi();
            if (!uiBuilt) return;
            SetVisible(true);

            if (Time.unscaledTime >= nextPoll)
            {
                nextPoll = Time.unscaledTime + PollInterval;
                PollRemote();
            }

            PumpSendQueue();
            TickStreams();
            TickTts();
            PollEmotes();
            TickEmoteAnims();

            var kb = Keyboard.current;
            if (kb == null) return;

            if (!typing)
            {
                if (Pressed(kb, Settings.OpenKey.Value, "T")) { if (CanOpen()) OpenChat("", Settings.OpenKey.Value); }
                else if (Settings.SlashOpensCommand.Value && kb.slashKey.wasPressedThisFrame && CanOpen()) OpenChat("/", null);
                return;
            }

            ForceCursor();
            UpdateMouse();

            if (dialogOpen) { HandleDialogKeys(kb); return; }   // the "open this link?" question swallows the keyboard

            if (kb.escapeKey.wasPressedThisFrame) { CloseChat(); return; }
            if (Pressed(kb, Settings.SendKey.Value, "Enter") && !KeyUtil.ShiftHeld(kb)) { HandleEnter(); return; }   // Shift+Enter = newline

            TypingFrame(kb);
        }

        [HideFromIl2Cpp]
        private bool CanOpen()
        {
            if (Time.timeScale < 0.01f) return false;

            // Don't hijack the key while the player is typing in some other text box (lobby code, etc.)
            var es = EventSystem.current;
            if (es != null)
            {
                var sel = es.currentSelectedGameObject;
                if (sel != null)
                {
                    var f = sel.GetComponent<TMP_InputField>();
                    if (f != null && f.isFocused) return false;
                }
            }
            return true;
        }

        // =====================================================================
        //  Keys
        // =====================================================================

        [HideFromIl2Cpp]
        private ButtonControl GetKey(Keyboard kb, string name)
        {
            if (kb.Pointer != keyCacheOwner) { keyCache.Clear(); keyCacheOwner = kb.Pointer; }

            ButtonControl c;
            if (keyCache.TryGetValue(name, out c)) return c;

            c = null;
            try
            {
                var ic = kb.GetChildControl(KeyUtil.ControlName(name));
                if (ic != null) c = ic.TryCast<ButtonControl>();
            }
            catch (Exception e) { LogOnce("Key " + name, e); }

            keyCache[name] = c;
            return c;
        }

        // If the configured key name is wrong (typo in the config file), fall back to the default so chat still works.
        [HideFromIl2Cpp]
        private bool Pressed(Keyboard kb, string keyName, string fallback)
        {
            var c = GetKey(kb, keyName);
            if (c == null && !string.Equals(keyName, fallback, StringComparison.OrdinalIgnoreCase))
            {
                if (loggedErrors.Add("badkey:" + keyName))
                    Plugin.Instance.Log.LogWarning("[TextChat] Unknown key '" + keyName + "' in the config - using " + fallback + " instead.");
                c = GetKey(kb, fallback);
            }
            return c != null && c.wasPressedThisFrame;
        }

        // =====================================================================
        //  Lobby / members
        // =====================================================================

        [HideFromIl2Cpp]
        private bool RefreshLobby()
        {
            ulong id = 0;
            try
            {
                if (steam == null && Time.unscaledTime >= nextSteamLookup)
                {
                    nextSteamLookup = Time.unscaledTime + 1f;
                    steam = UnityEngine.Object.FindObjectOfType<SteamManager>();
                }

                if (steam != null && steam.IsInLobby)
                {
                    var cid = steam.CurrentLobbySteamId;
                    id = cid.m_SteamID;
                    if (id != 0 && id != currentLobby) lobbySteam = cid;
                }
            }
            catch (Exception e)
            {
                LogOnce("RefreshLobby", e);
                id = 0;
            }

            if (id != currentLobby)
            {
                currentLobby = id;
                OnLobbyChanged();
            }

            return currentLobby != 0;
        }

        [HideFromIl2Cpp]
        private void OnLobbyChanged()
        {
            Dbg("lobby changed -> " + currentLobby);

            lastSeq.Clear();
            ring.Clear();
            sendQueue.Clear();
            initialMembers.Clear();
            members.Clear();
            versions.Clear();
            missing.Clear();
            pendingJoin.Clear();
            recv.Clear();
            snapshotDone = false;
            entries.Clear();
            entryIdx.Clear();
            scroll = targetScroll = 0f;
            nextPoll = 0f;

            if (currentLobby == 0) return;

            try
            {
                selfId = SteamUser.GetSteamID().m_SteamID;
                selfName = TextRules.SanitizeName(SteamFriends.GetPersonaName());
                SteamMatchmaking.SetLobbyMemberData(lobbySteam, KeyName, selfName);
                SteamMatchmaking.SetLobbyMemberData(lobbySteam, KeyVer, Plugin.Version);
                SteamMatchmaking.SetLobbyMemberData(lobbySteam, KeyMsgs, "");
            }
            catch (Exception e) { LogOnce("OnLobbyChanged", e); }

            EnsureUi();
            AddLocal(LocalKind.Info, "Text Chat: press " + Settings.OpenKey.Value + " to chat, or / for commands.");
        }

        [HideFromIl2Cpp]
        internal IEnumerable<string> MemberNames()
        {
            foreach (var kv in members) yield return kv.Value;
        }

        [HideFromIl2Cpp]
        private string ResolveName(CSteamID member)
        {
            string n = SteamMatchmaking.GetLobbyMemberData(lobbySteam, member, KeyName);
            if (string.IsNullOrWhiteSpace(n)) n = SteamFriends.GetFriendPersonaName(member);
            if (string.IsNullOrWhiteSpace(n) || n == "[unknown]") return null;
            return TextRules.SanitizeName(n);
        }

        [HideFromIl2Cpp]
        private bool AllowRecv(ulong id, float now)
        {
            (float start, int count) w;
            if (!recv.TryGetValue(id, out w) || now - w.start > RecvWindow) w = (now, 0);
            w.count++;
            recv[id] = w;
            return w.count <= RecvBurst;
        }

        [HideFromIl2Cpp]
        private void PollRemote()
        {
            int count = SteamMatchmaking.GetNumLobbyMembers(lobbySteam);
            float now = Time.unscaledTime;

            var present = new List<CSteamID>(count);
            for (int i = 0; i < count; i++)
            {
                CSteamID m = SteamMatchmaking.GetLobbyMemberByIndex(lobbySteam, i);
                if (m.m_SteamID != 0) present.Add(m);
            }

            // Steam always lists us ourselves. If it doesn't, the member list isn't ready yet: skip this poll.
            bool selfListed = false;
            foreach (var m in present) if (m.m_SteamID == selfId) { selfListed = true; break; }
            if (!selfListed && selfId != 0) { Dbg("member list not ready (self missing) - skipping poll"); return; }

            if (!snapshotDone)
                foreach (var m in present) initialMembers.Add(m.m_SteamID);

            // ---- messages ----
            foreach (var m in present)
            {
                ulong id = m.m_SteamID;
                if (id == selfId) continue;

                var list = ParsePayload(SteamMatchmaking.GetLobbyMemberData(lobbySteam, m, KeyMsgs));

                long last;
                if (!lastSeq.TryGetValue(id, out last))
                {
                    if (initialMembers.Contains(id))
                    {
                        // Someone who was already here when we joined: skip whatever is in their buffer.
                        long max = 0;
                        foreach (var e in list) if (e.Key > max) max = e.Key;
                        lastSeq[id] = max;
                        continue;
                    }
                    last = 0; // joined after us: show everything they send
                }

                long newest = last;
                foreach (var e in list)
                {
                    if (e.Key <= last) continue;
                    if (e.Key > newest) newest = e.Key;
                    if (!AllowRecv(id, now)) { Dbg("flood-dropped message from " + id); continue; }

                    Dbg("recv from " + id + ": " + e.Value);
                    AddChatLine(id, ResolveName(m) ?? "Player", e.Value, true);
                }
                lastSeq[id] = newest;
            }

            // ---- versions (checked every couple of seconds, not every poll) ----
            if (now >= nextVersionCheck)
            {
                nextVersionCheck = now + 2f;
                foreach (var m in present)
                {
                    ulong id = m.m_SteamID;
                    if (id == selfId || versions.ContainsKey(id)) continue;
                    string v = SteamMatchmaking.GetLobbyMemberData(lobbySteam, m, KeyVer);
                    if (string.IsNullOrEmpty(v)) continue;

                    v = TextRules.Sanitize(v, 16);
                    versions[id] = v;
                    if (v != Plugin.Version)
                        AddLocal(LocalKind.Info, (ResolveName(m) ?? "A player") + " is using Text Chat v" + v + " (you have v" + Plugin.Version + "). Some features may not work between versions.");
                }
            }

            // ---- joined / left ----
            var presentIds = new HashSet<ulong>();
            foreach (var m in present)
            {
                ulong id = m.m_SteamID;
                presentIds.Add(id);
                if (id == selfId) continue;

                if (!snapshotDone)
                {
                    string first0 = ResolveName(m);
                    members[id] = first0 ?? "Player";
                    if (first0 != null) Plugin.Mutes.UpdateName(id, first0);
                    continue;
                }

                missing.Remove(id);

                string known;
                if (!members.TryGetValue(id, out known))
                {
                    float first;
                    if (!pendingJoin.TryGetValue(id, out first)) { first = now; pendingJoin[id] = now; }

                    string n = ResolveName(m);
                    if (n != null || now - first >= 3f)
                    {
                        pendingJoin.Remove(id);
                        members[id] = n ?? "Player";
                        if (n != null) Plugin.Mutes.UpdateName(id, n);
                        Dbg("joined: " + members[id]);
                        AddJoinLeave(id, members[id], true);
                    }
                }
                else if (known == "Player")
                {
                    string n = ResolveName(m);
                    if (n != null) { members[id] = n; Plugin.Mutes.UpdateName(id, n); }
                }
            }

            if (snapshotDone)
            {
                var gone = new List<ulong>();
                foreach (var kv in members)
                {
                    if (presentIds.Contains(kv.Key)) continue;
                    int c;
                    missing.TryGetValue(kv.Key, out c);
                    c++;
                    missing[kv.Key] = c;
                    if (c >= 2) gone.Add(kv.Key); // must be missing for two polls in a row
                }
                foreach (var id in gone)
                {
                    Dbg("left: " + members[id]);
                    AddJoinLeave(id, members[id], false);
                    members.Remove(id);
                    versions.Remove(id);
                    missing.Remove(id);
                    lastSeq.Remove(id);
                    recv.Remove(id);
                    initialMembers.Remove(id);
                }

                var stale = new List<ulong>();
                foreach (var kv in pendingJoin) if (!presentIds.Contains(kv.Key)) stale.Add(kv.Key);
                foreach (var id in stale) pendingJoin.Remove(id);
            }

            snapshotDone = true;
        }

        [HideFromIl2Cpp]
        private List<KeyValuePair<long, string>> ParsePayload(string raw)
        {
            var list = new List<KeyValuePair<long, string>>();
            if (string.IsNullOrEmpty(raw) || raw.Length > 8192) return list;

            var parts = raw.Split(';');
            if (parts[0] != PayloadTag)
            {
                if (!warnedNewProtocol)
                {
                    warnedNewProtocol = true;
                    AddLocal(LocalKind.Info, "A player is using a newer Text Chat that sends a message format this version can't read. Update the mod to see their messages.");
                }
                return list;
            }

            for (int i = 1; i < parts.Length && list.Count < MaxEntriesPerPayload; i++)
            {
                string p = parts[i];
                int bar = p.IndexOf('|');
                if (bar <= 0) continue;
                long seq;
                if (!long.TryParse(p.Substring(0, bar), out seq)) continue;
                try
                {
                    string text = Encoding.UTF8.GetString(Convert.FromBase64String(p.Substring(bar + 1)));
                    list.Add(new KeyValuePair<long, string>(seq, text));
                }
                catch { }
            }
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            return list;
        }

        // =====================================================================
        //  Sending
        // =====================================================================

        // Cleans the text and queues it as ONE message - long text is no longer split into smaller
        // messages. `full` is already capped to MaxInputChars by Prepare, and SendChunk's payload
        // trim (MaxPayloadBytes) stays as a safety net for oversized rings.
        [HideFromIl2Cpp]
        private void QueueMessage(string raw)
        {
            if (Settings.Autocorrect.Value)
            {
                List<string> changes;
                try
                {
                    raw = Autocorrect.Fix(raw, out changes);
                }
                catch (Exception e)
                {
                    LogOnce("Autocorrect", e);
                    changes = null;    // the message MUST still go out - raw text, uncorrected
                }
                if (changes != null && changes.Count > 0)
                    AddLocal(LocalKind.Info, "Autocorrect: " + string.Join(", ", changes.Take(12)) + (changes.Count > 12 ? ", ..." : ""));
            }

            bool linkRemoved;
            string full = TextRules.Prepare(raw, TextRules.MaxInputChars, Settings.BlockLinks.Value, Settings.FilterProfanity.Value, out linkRemoved);
            if (full.Length == 0) return;

            if (linkRemoved) AddLocal(LocalKind.Info, "Links aren't allowed in chat - the link in your message was removed.");

            sendQueue.Enqueue(full);
            PumpSendQueue();

            // Auto-TTS: plain chat messages are also spoken (off by default, /ttsconfig AutoTTS).
            // /me and /commands never reach this method, so they are excluded by design.
            // Only speak when the message will actually go out this frame: with no lobby yet,
            // the send sits in the queue (PumpSendQueue bails on currentLobby == 0), so speaking
            // now would make you "say" a message that hasn't been delivered. The SEND cooldown is
            // already guaranteed by CheckCooldown; the separate AUTO-TTS anti-spam cooldown
            // (TtsAutoCooldownSecs == SendCooldown) is enforced inside QueueSpeech (ttsAutoNextAllowed),
            // so rapid messages are dropped there.
            if (currentLobby != 0 && Settings.TtsAuto.Value && Settings.TtsEnabled.Value) QueueSpeech(full, true);
        }

        [HideFromIl2Cpp]
        private void PumpSendQueue()
        {
            if (sendQueue.Count == 0 || currentLobby == 0) return;
            if (Time.unscaledTime < nextSendAllowed) return;
            SendChunk(sendQueue.Dequeue(), false);
        }

        // `text` is already sanitized, link-stripped and filtered.
        [HideFromIl2Cpp]
        private void SendChunk(string text, bool action)
        {
            string wire = (action ? ActionMark : "") + text;
            AddChatLine(selfId, selfName, wire, false);

            long seq = Math.Max(lastSentSeq + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            lastSentSeq = seq;
            ring.Enqueue(new KeyValuePair<long, string>(seq, wire));
            while (ring.Count > RingSize) ring.Dequeue();

            string payload;
            int trimmed = 0;
            while (true)
            {
                var sb = new StringBuilder(PayloadTag);
                foreach (var e in ring)
                {
                    sb.Append(';').Append(e.Key).Append('|')
                      .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(e.Value)));
                }
                payload = sb.ToString();
                if (Encoding.UTF8.GetByteCount(payload) <= MaxPayloadBytes || ring.Count <= 1) break;
                ring.Dequeue();
                trimmed++;
            }
            if (trimmed > 0) Dbg("send: payload over " + MaxPayloadBytes + " bytes; dropped " + trimmed + " old ring entr" + (trimmed == 1 ? "y" : "ies") + " to fit (peers see them from the next message)");

            Dbg("send: " + wire + "  (payload " + payload.Length + " chars)");
            SteamMatchmaking.SetLobbyMemberData(lobbySteam, KeyMsgs, payload);
            nextSendAllowed = Time.unscaledTime + SendCooldown;
        }

        // Shows a local error and returns false when the player is sending too fast.
        [HideFromIl2Cpp]
        private bool CheckCooldown()
        {
            float now = Time.unscaledTime;
            if (now >= nextSendAllowed && sendQueue.Count == 0) return true;

            if (now >= nextCooldownNotice)
            {
                nextCooldownNotice = now + 1f;
                float wait = Mathf.Max(0.1f, nextSendAllowed - now);
                if (sendQueue.Count > 0) wait = Mathf.Max(wait, sendQueue.Count * SendCooldown);
                AddLocal(LocalKind.Error, "You're sending messages too fast. Wait " + wait.ToString("0.0", CultureInfo.InvariantCulture) + "s and try again.");
            }
            return false;
        }

        // =====================================================================
        //  Open / close / typing
        // =====================================================================

        [HideFromIl2Cpp]
        private void OpenChat(string prefill, string openKeyName)
        {
            if (!uiBuilt) return;

            // If the previous chat closed less than 2 frames ago its actions are still disabled: give them back first.
            if (unblockAtFrame > 0) { UnblockGameInput(); unblockAtFrame = 0; }

            typing = true;
            openedFrame = Time.frameCount;
            openedWithSlash = prefill == "/";
            focusTries = 0;
            refocusAtFrame = 0;
            scroll = targetScroll = 0f;
            draggingBar = draggingInputBar = false;
            cycling = false;
            arrowPicked = false;
            sugResult = null;
            selected = 0;
            navRestoreCaret = -1;
            histIndex = -1;
            histShown = "";
            hasDraft = false; draftText = ""; draftCaret = 0;
            ClearSelection();
            dialogOpen = false;
            if (dialogGo != null) dialogGo.SetActive(false);

            openDisplay = "";
            try
            {
                var kb = Keyboard.current;
                if (kb != null && openKeyName != null)
                {
                    var c = GetKey(kb, openKeyName);
                    if (c != null) openDisplay = c.displayName ?? "";
                }
            }
            catch { }

            BlockGameInput();

            savedLock = Cursor.lockState;
            savedVisible = Cursor.visible;
            ForceCursor();

            inputBar.SetActive(true);
            SetInput(prefill, prefill.Length);
            if (prefill.Length > 0) Recompute(prefill, prefill.Length);

            // Re-measure the input height from the (prefilled) text: the bar may have been left
            // at a grown height from the previous session, so force the first pass to recompute.
            heightCacheLen = -1;
            inputScroll = targetInputScroll = 0f; // fresh session: start at the top, auto-scroll armed
            inputScrollX = targetInputScrollX = 0f; // ...and at the left edge (a wide prefill slides to the caret on the first pass)
            UpdateInputHeight();

            try
            {
                var kb = Keyboard.current;
                if (kb != null)
                {
                    kb.SetIMEEnabled(true);
                    float s = Scale();
                    PanelScreenRect(out float left, out float bottom, out float right, out float top);
                    kb.SetIMECursorPosition(new Vector2(left + 20f * s, bottom + curBarH * 0.5f * s));
                }
            }
            catch (Exception e) { LogOnce("IME", e); }

            input.Select();
            input.ActivateInputField();
        }

        [HideFromIl2Cpp]
        private void CloseChat()
        {
            if (!typing) return;
            typing = false;
            draggingBar = false;
            draggingInputBar = false;
            scroll = targetScroll = 0f;
            inputScroll = targetInputScroll = 0f;
            cycling = false;
            arrowPicked = false;
            sugResult = null;
            histIndex = -1;
            histShown = "";
            hasDraft = false; draftText = ""; draftCaret = 0;
            ClearSelection();
            if (dialogOpen) { dialogOpen = false; dialogUrl = null; if (dialogGo != null) dialogGo.SetActive(false); }

            try { if (input != null) input.DeactivateInputField(); } catch { }
            if (inputBar != null) inputBar.SetActive(false);
            if (input != null) input.text = "";

            try
            {
                Cursor.lockState = savedLock;
                Cursor.visible = savedVisible;
            }
            catch { }

            try
            {
                var kb = Keyboard.current;
                if (kb != null) kb.SetIMEEnabled(false);
            }
            catch { }

            // Give the game's actions back a couple of frames later so the Enter/Escape that closed the
            // chat doesn't also trigger something in-game (pause menu etc.).
            unblockAtFrame = Time.frameCount + 2;
        }

        [HideFromIl2Cpp]
        private void SetInput(string s, int caret)
        {
            input.text = s;
            input.caretPosition = Mathf.Clamp(caret, 0, s.Length);
        }

        [HideFromIl2Cpp]
        private void HandleEnter()
        {
            string msg = input.text ?? "";
            if (string.IsNullOrWhiteSpace(msg)) { CloseChat(); return; }
            string typed = msg;

            // Enter runs/sends exactly what is in the box. (Tab is the only way to apply a
            // highlighted suggestion — an earlier Enter-auto-apply splice re-inserted the
            // completion after Tab had already put it in, doubling it and failing the command.)

            // "/command" is run locally and never sent. "//text" sends "/text".
            if (msg[0] == '/' && !msg.StartsWith("//", StringComparison.Ordinal))
            {
                if (!CommandEngine.IsSecretCommand(typed, cmdCtx)) PushHistory(typed);   // an API key must not be kept for Up-arrow recall
                CloseChat();
                try { RunCommand(msg.Trim()); }
                catch (Exception e)
                {
                    LogOnce("Command", e);
                    AddLocal(LocalKind.Error, "That command failed: " + e.Message);
                }
                return;
            }
            if (msg.StartsWith("//", StringComparison.Ordinal)) msg = msg.Substring(1);

            if (!CheckCooldown())
            {
                refocusAtFrame = Time.frameCount + 1; // too fast: keep the box open with the text still in it
                return;
            }

            PushHistory(typed);
            CloseChat();
            try { QueueMessage(msg); }
            catch (Exception e) { LogOnce("Send", e); }
        }

        [HideFromIl2Cpp]
        private void EnsureFocus()
        {
            if (input.isFocused) { focusTries = 0; return; }
            if (Time.frameCount - openedFrame <= 2) return;

            bool force = refocusAtFrame > 0 && Time.frameCount >= refocusAtFrame;
            if (force) refocusAtFrame = 0;
            else if (focusTries >= 60 || Time.frameCount % 10 != 0) return;

            focusTries++;
            input.Select();
            input.ActivateInputField();
        }

        private static void ForceCursor()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        // Runs every frame while typing: Up/Down history, suggestion tracking, Tab.
        [HideFromIl2Cpp]
        private void TypingFrame(Keyboard kb)
        {
            string txt = input.text ?? "";
            int caret = Mathf.Clamp(input.caretPosition, 0, txt.Length);

            if (txt.IndexOf('\t') >= 0)
            {
                int removedBefore = 0;
                for (int i = 0; i < caret && i < txt.Length; i++) if (txt[i] == '\t') removedBefore++;
                txt = txt.Replace("\t", "");
                caret = Mathf.Clamp(caret - removedBefore, 0, txt.Length);
                SetInput(txt, caret);
            }

            float now = Time.unscaledTime;
            bool up = repUp.Pulse(kb.upArrowKey.isPressed, kb.upArrowKey.wasPressedThisFrame, now);
            bool down = repDown.Pulse(kb.downArrowKey.isPressed, kb.downArrowKey.wasPressedThisFrame, now);

            // While Shift is held, suppress history recall AND suggestion nav so the native
            // Shift+Up/Down text selection (the input's own EventSystem handling) works.
            // The Pulse calls above are deliberately NOT gated — keeping them warm avoids an
            // instant surprise recall the moment Shift is released.
            if (KeyUtil.ShiftHeld(kb)) { up = false; down = false; }

            // Browsing sent messages: Up at the START of the text enters history (the in-progress
            // text is saved as a draft); Down past the newest entry restores the draft
            // (Discord-style). Inside history both arrows walk freely — each recall leaves the
            // caret at the end, so caret-at-end + Down = newer holds naturally. Any other caret
            // position leaves Up/Down to the native line navigation (multi-line mode).
            bool inHist = histIndex >= 0 && txt == histShown;
            if (histIndex >= 0 && !inHist)
            {
                // you typed something: history mode is over (and the pre-recall draft is discarded)
                histIndex = -1; histShown = "";
                hasDraft = false; draftText = ""; draftCaret = 0;
            }

            bool sugActive = sugResult != null && sugResult.Items.Count > 0;
            // While a suggestion popup is active, Up/Down keep navigating suggestions (command
            // completion flow is untouched); otherwise Up recalls history, but only with the
            // caret at position 0 (mid-text Up/Down is left to native line navigation).
            if ((up || down) && inputHistory.Count > 0 && (inHist || (up && !sugActive && caret == 0)))
            {
                BrowseHistory(up, inHist);
            }
            else if (inHist)
            {
                // an old message is showing: no suggestion popup until you edit it
                if (sugResult != null) { sugResult = null; popupDirty = true; }
            }
            else
            {
                if ((up || down) && sugActive)
                {
                    int n = sugResult.Items.Count;
                    selected = down ? (selected + 1) % n : (selected - 1 + n) % n;
                    arrowPicked = true;
                    navRestoreCaret = sugCaret;
                    popupDirty = true;
                }
                else
                {
                    if (cycling && txt != lastAppliedText) cycling = false;
                    if (!cycling && (txt != sugText || caret != sugCaret)) Recompute(txt, caret);
                }
            }

            if (repTab.Pulse(kb.tabKey.isPressed, kb.tabKey.wasPressedThisFrame, now)) HandleTab(txt, caret);

            EnsureFocus();
        }

        [HideFromIl2Cpp]
        private void Recompute(string txt, int caret)
        {
            sugResult = CommandEngine.Suggest(txt, caret, cmdCtx, false);
            sugText = txt;
            sugCaret = caret;
            selected = 0;
            popupDirty = true;
        }

        // Minecraft-style: Tab applies the highlighted suggestion; pressing Tab again cycles through the rest.
        [HideFromIl2Cpp]
        private void HandleTab(string txt, int caret)
        {
            if (cycling && txt == lastAppliedText && cycleItems != null && cycleItems.Count > 0)
            {
                // After Up/Down the highlighted entry is what Tab applies; otherwise Tab moves on to the next one.
                if (arrowPicked) cycleIndex = Mathf.Clamp(selected, 0, cycleItems.Count - 1);
                else cycleIndex = (cycleIndex + 1) % cycleItems.Count;
                arrowPicked = false;
                ApplyCycle(txt);
                return;
            }

            var r = CommandEngine.Suggest(txt, caret, cmdCtx, true);
            if (r.Items.Count == 0) return;

            int idx = 0;
            if (sugResult != null && sugResult.Items.Count == r.Items.Count) idx = Mathf.Clamp(selected, 0, r.Items.Count - 1);
            arrowPicked = false;

            sugResult = r;
            cycleItems = r.Items;
            cycleStart = r.Start;
            cycleEnd = r.End;
            cycleIndex = idx;
            cycling = true;
            ApplyCycle(txt);
        }

        [HideFromIl2Cpp]
        private void ApplyCycle(string txt)
        {
            var item = cycleItems[cycleIndex];
            int end = Mathf.Min(cycleEnd, txt.Length);
            string newText = txt.Substring(0, Mathf.Min(cycleStart, txt.Length)) + item.Text + txt.Substring(end);
            int newCaret = cycleStart + item.Text.Length;

            lastAppliedText = newText;
            SetInput(newText, newCaret);
            cycleEnd = newCaret;

            sugText = newText;
            sugCaret = newCaret;
            selected = cycleIndex;
            popupDirty = true;
        }

        // Disable the game's gameplay input actions while typing (UI actions stay on so the text box works).
        [HideFromIl2Cpp]
        private void BlockGameInput()
        {
            try
            {
                var list = InputSystem.ListEnabledActions();
                for (int i = 0; i < list.Count; i++)
                {
                    var a = list[i];
                    if (a == null) continue;
                    string map = "";
                    try { var m = a.actionMap; if (m != null) map = m.name ?? ""; } catch { }
                    if (map.StartsWith("UI", StringComparison.OrdinalIgnoreCase)) continue;
                    a.Disable();
                    blocked.Add(a);
                }
            }
            catch (Exception e) { LogOnce("BlockInput", e); }
        }

        [HideFromIl2Cpp]
        private void UnblockGameInput()
        {
            foreach (var a in blocked)
            {
                try { a.Enable(); } catch { }
            }
            blocked.Clear();
        }

        // =====================================================================
        //  Stream chat (Twitch / YouTube) shown in the game chat, only on this player's screen
        // =====================================================================

        [HideFromIl2Cpp]
        private void TickStreams()
        {
            if (streams == null) streams = new StreamLinker(Settings.GetStreamConfig, () => Time.unscaledTime);
            streams.Tick(true, DeliverStream);
        }

        // Twitch emote images: EmoteLoader finished byte blobs on the worker thread; turn them into
        // sprites here (main thread only) and grow the lines that use them.
        [HideFromIl2Cpp]
        private void PollEmotes()
        {
            var ready = EmoteLoader.Poll();
            if (ready.Count == 0) return;
            for (int i = 0; i < ready.Count; i++)
            {
                var r = ready[i];
                Sprite s = (r.Frames != null) ? MakeAnimSprite(r) : MakeEmoteSprite(r.Bytes);
                if (s == null) continue; // the decode failed; the emote is absent, the names stay in the text
                emoteSprites[r.Id] = s;
                for (int j = 0; j < entries.Count; j++)
                {
                    var e = entries[j];
                    if (e.EmoteIds != null && e.EmoteIds.IndexOf(r.Id) >= 0)
                    {
                        e.Seg = null;   // a sprite arrived: rebuild the inline layout (the name becomes an image)
                        e.Dirty = 3;    // BodyHeight re-measures with the new layout
                    }
                }
            }
        }

        // bytes -> pure-managed decode (PNG: PngDecoder, animated GIF: GifDecoder, dispatched on
        // the magic bytes) -> scale to the display height (PngDecoder.ScaleToHeight) -> the exact
        // MakeRgbaSprite blob -> sprite. Full-res source scaled to ~EmoteH() keeps the result sharp.
        // ImageConversion.LoadImage is unusable in this IL2CPP build (MissingMethodException on
        // ReadOnlySpan<T>.GetPinnableReference), so the decode is written from scratch.
        // Unsupported or corrupt data returns null: the emote simply stays as text (no crash, no hang).
        [HideFromIl2Cpp]
        private Sprite MakeEmoteSprite(byte[] bytes)
        {
            try
            {
                byte[] blob;
                if (bytes != null && bytes.Length >= 3 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F')
                    blob = GifDecoder.ToRgbaBlob(bytes); // animated emotes: their first non-blank frame
                else
                    blob = PngDecoder.ToRgbaBlob(bytes);
                if (blob == null) return null; // unsupported/corrupt image: the emote stays as text
                blob = PngDecoder.ScaleToHeight(blob, (int)Mathf.Ceil(EmoteH())); // full-res -> exact display height
                if (blob == null) return null;
                return MakeRgbaSprite(blob);
            }
            catch (Exception e)
            {
                LogOnce("EmoteImage", e);
                return null;
            }
        }

        // One animated emote: the Texture2D + Sprite are created once (same parameters as
        // MakeRgbaSprite, so the layout code sees an ordinary sprite); afterwards only the pixel
        // buffer is swapped in (SetPixels32 + Apply) when the frame's delay comes due.
        private sealed class EmoteAnim
        {
            public Texture2D Tex;
            public Color32[][] Frames;   // scaled frames, playback order
            public int[] DelaysCs;       // centiseconds, parallel to Frames
            public int Index;
            public float NextSwap;       // Time.unscaledTime at which the next swap is due
        }

        // Animated emote: scale every full-canvas frame to the display height, build ONE
        // texture+sprite from frame 0 (MakeRgbaSprite), and keep the rest as Color32 buffers
        // for the per-frame swap (TickEmoteAnims). Returns the sprite (registered in
        // emoteAnims), or null on any failure — the emote stays as text, as for a bad still.
        [HideFromIl2Cpp]
        private Sprite MakeAnimSprite(EmoteReady r)
        {
            Sprite created = null;     // tracked so ANY failure path (null or exception) can release what was built
            Texture2D createdTex = null;
            try
            {
                if (r.Frames == null || r.Frames.Length == 0) return null;
                int n = r.Frames.Length;
                int targetH = (int)Mathf.Ceil(EmoteH());
                var scaled = new byte[n][];
                for (int i = 0; i < n; i++)
                {
                    scaled[i] = PngDecoder.ScaleToHeight(r.Frames[i], targetH); // full-res -> display height
                    if (scaled[i] == null) return null; // a corrupt frame: the whole emote stays as text
                }
                var s = MakeRgbaSprite(scaled[0]); // builds the Texture2D + Sprite we will swap into
                if (s == null) return null;
                created = s;
                var anim = new EmoteAnim { Tex = s.texture, DelaysCs = r.FrameDelaysCs };
                createdTex = s.texture;
                var frames = new Color32[n][];
                for (int i = 0; i < n; i++)
                {
                    frames[i] = RgbaToColor32(scaled[i]);
                    if (frames[i] == null)
                    {
                        // A later frame failed to decode: drop the texture + sprite we already built so we don't leak them.
                        try { if (createdTex != null) UnityEngine.Object.DestroyImmediate(createdTex); } catch { }
                        try { if (created != null) UnityEngine.Object.DestroyImmediate(created); } catch { }
                        return null;
                    }
                }
                if (anim.Tex == null)
                {
                    try { if (created != null) UnityEngine.Object.DestroyImmediate(created); } catch { }
                    return null; // no texture to swap into: shouldn't happen
                }
                anim.Frames = frames;
                anim.Index = 0;
                // frame 0's delay (defensive: a missing/short delay table still plays at 10 cs instead of throwing)
                int firstDelay = (r.FrameDelaysCs != null && r.FrameDelaysCs.Length > 0) ? r.FrameDelaysCs[0] : 10;
                anim.NextSwap = Time.unscaledTime + firstDelay / 100f;
                emoteAnims[r.Id] = anim;
                return s;
            }
            catch (Exception e)
            {
                try { if (createdTex != null) UnityEngine.Object.DestroyImmediate(createdTex); } catch { }
                try { if (created != null) UnityEngine.Object.DestroyImmediate(created); } catch { }
                LogOnce("EmoteAnim", e);
                return null;
            }
        }

        // Swaps in the next frame of every animated emote whose delay has come due. Cheap when
        // there are none; runs every lobby tick (PollEmotes does too).
        [HideFromIl2Cpp]
        private void TickEmoteAnims()
        {
            if (emoteAnims.Count == 0) return;
            float now = Time.unscaledTime;
            foreach (var kv in emoteAnims)
            {
                var a = kv.Value;
                if (a == null || a.Tex == null || a.Frames == null || a.Frames.Length == 0 ||
                    a.DelaysCs == null || a.DelaysCs.Length == 0 || a.DelaysCs.Length != a.Frames.Length) continue; // malformed: skip instead of throwing every tick
                if (now < a.NextSwap) continue;
                int next = (a.Index + 1) % a.Frames.Length;
                a.Tex.SetPixels32(a.Frames[next]);
                a.Tex.Apply();
                a.Index = next;
                a.NextSwap = now + a.DelaysCs[next] / 100f;
            }
        }

        // Emote name character set: [A-Za-z0-9_-]. FindEmoteOccs scans for maximal runs of
        // these in the content and whole-token-matches them against the line's emote names,
        // so "Kappa" inside "Kappa1" never counts (and a sender name equal to an emote is
        // untouched — it's not in the content region).
        [HideFromIl2Cpp]
        private static bool IsNameCh(char c)
        {
            return char.IsLetterOrDigit(c) || c == '_' || c == '-';
        }

        // The line's emote occurrences in Rich coordinates: every maximal name-token of the
        // CONTENT region that whole-equals one of the line's emote names (name -> id, first
        // wins). `content` must be the exact string spliced into `rich` — it sits at the END
        // of rich (name/extra always precede it), so a LastIndexOf anchor is safe. Esc turns
        // user < > into U+2039/203A, so an ASCII < in content is always one of OUR rich tags
        // (links) and is skipped, never part of a token. Occurrences come out in Rich order.
        [HideFromIl2Cpp]
        private static List<EmoteOcc> FindEmoteOccs(string rich, string content, Dictionary<string, string> emoteNames)
        {
            var list = new List<EmoteOcc>();
            if (rich == null || content == null || emoteNames == null || emoteNames.Count == 0) return list;

            int baseIdx = rich.LastIndexOf(content, StringComparison.Ordinal);
            if (baseIdx < 0) return list;

            var byName = new Dictionary<string, string>();   // emoteNames is id -> name; invert it
            foreach (var kv in emoteNames)
                if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value) && !byName.ContainsKey(kv.Value))
                    byName[kv.Value] = kv.Key;
            if (byName.Count == 0) return list;

            int from = 0;
            while (from < content.Length)
            {
                int lt = content.IndexOf('<', from);
                int end = lt < 0 ? content.Length : lt;
                while (from < end)
                {
                    int i = from;
                    while (i < end && IsNameCh(content[i])) i++;
                    if (i > from)
                    {
                        string token = content.Substring(from, i - from);
                        string id;
                        if (byName.TryGetValue(token, out id))
                            list.Add(new EmoteOcc { Id = id, Name = token, Start = baseIdx + from, End = baseIdx + i });
                        from = i;
                    }
                    else from++;
                }
                if (lt < 0) break;
                int gt = content.IndexOf('>', lt + 1);
                from = gt < 0 ? content.Length : gt + 1;
            }
            return list;
        }

        [HideFromIl2Cpp]
        private void DeliverStream(StreamEvent e)
        {
            switch (e.Kind)
            {
                case StreamEventKind.Message:
                    AddStreamLine(e.Message);
                    break;
                case StreamEventKind.Status:
                    AddLocal(LocalKind.Info, e.Source == "Stream link" ? "Stream link: " + e.Text : e.Source + ": " + e.Text);
                    break;
                case StreamEventKind.Error:
                    AddLocal(LocalKind.Error, e.Source == "Stream link" ? e.Text : e.Source + ": " + e.Text);
                    break;
            }
        }

        // viewer messages are untrusted text: same cleaning as chat from other players
        [HideFromIl2Cpp]
        private void AddStreamLine(StreamMessage m)
        {
            string name = TextRules.SanitizeName(m.Name);
            bool linkRemoved;
            string text = TextRules.Prepare(m.Text ?? "", 500, Settings.BlockLinks.Value, Settings.FilterProfanity.Value, out linkRemoved);
            if (text.Length == 0 && m.Extra == null) return;

            List<string> urls = null;
            string content;
            if (Settings.BlockLinks.Value) content = TextRules.Esc(text);
            else
            {
                urls = new List<string>();
                content = TextRules.Linkify(text, urls, 3);
                if (urls.Count == 0) urls = null;
            }

            string color = m.ColorHex;
            if (string.IsNullOrEmpty(color) || color.Length != 6) color = NameColor(StableHash(name));

            string icon = PlatformIcon(m.Platform);
            string extra = m.Extra != null ? "<color=#FFD54F>[" + TextRules.Esc(TextRules.Sanitize(m.Extra, 40)) + "]</color> " : "";

            string body = m.IsAction
                ? icon + "<i><color=#" + color + ">* " + TextRules.Esc(name) + " " + content + "</color></i>"
                : icon + "<color=#" + color + ">" + TextRules.Esc(name) + "</color>: " + extra + content;

            AddEntry(Stamp(), body, urls, m.Platform, m.EmoteIds, m.EmoteNames, content, BadgeFor(m.Platform));
        }

        // same name -> same color, every run
        private static ulong StableHash(string s)
        {
            ulong h = 1469598103934665603UL;
            foreach (var ch in s) { h ^= ch; h *= 1099511628211UL; }
            return h;
        }

        // =====================================================================
        //  Lines
        // =====================================================================

        [HideFromIl2Cpp]
        private string Stamp()
        {
            if (!Settings.Timestamps.Value) return "";
            DateTime t = DateTime.Now;
            string s = Settings.Timestamp24Hour.Value
                ? t.ToString("HH:mm", CultureInfo.InvariantCulture)
                : t.ToString("h:mm tt", CultureInfo.InvariantCulture);
            return "<color=#7F8794>[" + s + "]</color> ";
        }

        // `raw` may start with ActionMark (a /me message). Remote text is cleaned again, so a modified client can't skip the filters.
        [HideFromIl2Cpp]
        private void AddChatLine(ulong steamId, string name, string raw, bool remote)
        {
            if (remote && Plugin.Mutes.IsMuted(steamId)) return;

            bool action = raw.Length > 0 && raw[0] == '\u0001';
            if (action) raw = raw.Substring(1);

            bool linkRemoved;
            // MaxInputChars, not MaxChars: messages now arrive whole (up to 450), so the display cap must match.
            string text = TextRules.Prepare(raw, TextRules.MaxInputChars, Settings.BlockLinks.Value, Settings.FilterProfanity.Value, out linkRemoved);
            if (text.Length == 0) return;

            bool mention = remote && Settings.MentionHighlight.Value &&
                           TextRules.Mentions(text, selfName, Settings.MentionPlainName.Value);

            // With BlockLinks off, web links become clickable (their real URL is kept in `urls`).
            List<string> urls = null;
            string content;
            if (Settings.BlockLinks.Value) content = TextRules.Esc(text);
            else
            {
                urls = new List<string>();
                content = TextRules.Linkify(text, urls, 3);
                if (urls.Count == 0) urls = null;
            }

            string body = action
                ? "<i><color=#C792EA>* " + TextRules.Esc(name) + " " + content + "</color></i>"
                : "<color=#" + NameColor(steamId) + ">" + TextRules.Esc(name) + "</color>: " + content;
            if (mention) body = "<mark=#FFD54F44>" + body + "</mark>";

            AddEntry(Stamp(), body, urls);
            if (mention) PlayPing();
        }

        [HideFromIl2Cpp]
        private void AddJoinLeave(ulong steamId, string name, bool joined)
        {
            string tail = joined ? "<color=#7CE3A1>Joined</color>" : "<color=#FF8A80>Left</color>";
            AddEntry(Stamp(), "<color=#" + NameColor(steamId) + ">" + TextRules.Esc(name) + "</color> " + tail);
        }

        internal enum LocalKind { Info, Success, Error }

        // Shown only to you - never sent to anyone.
        [HideFromIl2Cpp]
        internal void AddLocal(LocalKind kind, string text)
        {
            string color = kind == LocalKind.Error ? "#FF6B6B" : kind == LocalKind.Success ? "#7CE3A1" : "#A9B4C6";
            string prefix = kind == LocalKind.Error ? "Error: " : "";
            AddEntry("", "<color=" + color + ">" + prefix + TextRules.Esc(text) + "</color>");
        }

        [HideFromIl2Cpp]
        private void AddEntry(string stamp, string rich, List<string> urls = null, StreamPlatform? platform = null, List<string> emotes = null, Dictionary<string,string> emoteNames = null, string content = null, string badge = null)
        {
            if (!uiBuilt) return;

            var e = new Entry { Stamp = stamp ?? "", StampW = (stamp != null && stamp.Length > 0) ? MeasureWidth(stamp) : 0f, Rich = rich, Plain = TextRules.StripTags((stamp ?? "") + rich), Urls = urls, Born = Time.unscaledTime, Platform = platform, Badge = badge, EmoteIds = (emotes != null && emotes.Count > 0) ? emotes : null };
            e.Emotes = FindEmoteOccs(rich, content, emoteNames);   // null/empty when the line has no emote names
            e.Height = BodyHeight(e);
            entries.Add(e);
            entryIdx[e] = entries.Count - 1;

            // Emote images load in the background (EmoteLoader); the line grows when one arrives.
            if (e.EmoteIds != null && Settings.StreamLinkShowEmotes.Value) EmoteLoader.Request(e.EmoteIds);

            // If the player is reading older messages, keep their view where it is.
                        if (typing && scroll > 1f) { scroll += e.Height + LineSpacing; targetScroll += e.Height + LineSpacing; }

            TrimHistory();
        }

        [HideFromIl2Cpp]
        private void TrimHistory()
        {
            int max = Mathf.Clamp(Settings.MaxHistory.Value, 50, 1000);
            if (entries.Count > max)
            {
                int k = entries.Count - max;
                for (int i = 0; i < k; i++) entryIdx.Remove(entries[i]);
                entries.RemoveRange(0, k);
            }
        }

        private static string NameColor(ulong steamId)
        {
            float h = (float)((steamId >> 2) % 360UL) / 360f;
            Color c = Color.HSVToRGB(h, 0.45f, 1f);
            return ((int)(c.r * 255f)).ToString("X2") + ((int)(c.g * 255f)).ToString("X2") + ((int)(c.b * 255f)).ToString("X2");
        }

        // =====================================================================
        //  Logging
        // =====================================================================

        [HideFromIl2Cpp]
        private void Dbg(string s)
        {
            try { if (Settings.DebugLog.Value) Plugin.Instance.Log.LogInfo("[TextChat] " + s); } catch { }
        }

        [HideFromIl2Cpp]
        private void LogOnce(string where, Exception e)
        {
            string key = where + ":" + e.GetType().Name + ":" + e.Message;
            if (loggedErrors.Add(key))
                Plugin.Instance.Log.LogWarning("[TextChat] " + where + " failed: " + e);
        }

        // One-shot info log (diagnostics): same key table as LogOnce, Info level.
        [HideFromIl2Cpp]
        private void LogOnceMsg(string where, string msg)
        {
            if (loggedErrors.Add(where + ":msg"))
                Plugin.Instance.Log.LogInfo("[TextChat] " + where + ": " + msg);
        }
    }

    // Minecraft-style key repeat: true on the first frame a key is down, then again on every repeat tick while it
    // stays down; released keys reset. `Time.unscaledTime` is the clock (codebase convention for timers).
    internal sealed class KeyRepeat
    {
        public const float Delay = 0.35f;     // first repeat after holding this long
        public const float Interval = 0.10f;  // then re-step this often
        private bool down;
        private float next;                   // unscaled time of the next repeat

        [HideFromIl2Cpp]
        public bool Pulse(bool isDown, bool wasPressed, float now)
        {
            if (!isDown) { down = false; next = 0f; return false; }
            bool fresh = wasPressed || !down; // press edge, or key already held before we started tracking
            if (fresh) { down = true; next = now + Delay; return true; }
            if (now >= next) { next = now + Interval; return true; }
            return false;
        }
    }
}
