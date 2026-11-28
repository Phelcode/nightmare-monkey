using Archipelago.MultiClient.Net;
using Archipelago.MultiClient.Net.MessageLog.Messages;
using Il2CppScheduleOne;
using Il2CppScheduleOne.DevUtilities;
using Il2CppScheduleOne.UI.Phone;
using MelonLoader;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Narcopelago
{
    /// <summary>
    /// In-game chat window connected to the Archipelago room chat.
    /// The window is always visible while in a game scene. The input field is
    /// only typable while the phone is open; press Enter in the field to send
    /// (anything works, including Archipelago commands like !hint - their
    /// results are logged here too). The log also shows item sends (unlocks,
    /// hints) and command results as they come in. While the chat field is
    /// focused we hold GameInput.IsTyping so letter hotkeys (e.g. T) don't
    /// fire while typing; Esc (back) and Tab (close phone) are forwarded to
    /// the phone manually on top of that lock.
    /// </summary>
    public static class NarcopelagoChat
    {
        /// <summary>
        /// Maximum number of chat lines kept in history.
        /// </summary>
        private const int MAX_HISTORY = 200;

        /// <summary>
        /// Maximum incoming messages processed per frame.
        /// </summary>
        private const int MAX_MESSAGES_PER_BATCH = 20;

        /// <summary>
        /// Tracks if we're in a game scene.
        /// </summary>
        private static bool _inGameScene = false;

        /// <summary>
        /// Tracks if we've subscribed to Archipelago message events.
        /// </summary>
        private static bool _eventsSubscribed = false;

        /// <summary>
        /// Root GameObject holding the overlay canvas (persists across scenes).
        /// </summary>
        private static GameObject _root = null;

        /// <summary>
        /// The chat window panel (always visible in game scenes).
        /// </summary>
        private static GameObject _panel = null;

        /// <summary>
        /// The chat log text component (lives on the scroll content).
        /// </summary>
        private static Text _logText = null;

        /// <summary>
        /// The scroll rect wrapping the chat log.
        /// </summary>
        private static ScrollRect _scrollRect = null;

        /// <summary>
        /// The scroll viewport rect.
        /// </summary>
        private static RectTransform _viewportRect = null;

        /// <summary>
        /// The scroll content rect (sized to fit the log text).
        /// </summary>
        private static RectTransform _contentRect = null;

        /// <summary>
        /// Whether the log sticks to the newest message at the bottom.
        /// Turns off when the user scrolls up.
        /// </summary>
        private static bool _stickToBottom = true;

        /// <summary>
        /// Set when the log was resized and should be pinned to the bottom next frame.
        /// </summary>
        private static bool _pinToBottomPending = false;

        /// <summary>
        /// Fixed width of the scroll content (panel 400 - margins - scrollbar).
        /// </summary>
        private const float CONTENT_WIDTH = 360f;

        /// <summary>
        /// Pixels scrolled per unit of mouse wheel delta.
        /// </summary>
        private const float WHEEL_SCROLL_SPEED = 45f;

        /// <summary>
        /// The chat message input field (only typable while the phone is open).
        /// </summary>
        private static InputField _inputField = null;

        /// <summary>
        /// Background image of the input field - the only chat graphic allowed to
        /// capture raycasts, and only while the chat input is active.
        /// </summary>
        private static Image _inputBg = null;

        /// <summary>
        /// Phone open state from the previous frame, used to detect phone open/close.
        /// </summary>
        private static bool _wasPhoneOpen = false;

        /// <summary>
        /// Pause (escape) menu open state from the previous frame.
        /// </summary>
        private static bool _wasPauseMenuOpen = false;

        /// <summary>
        /// Whether the chat input is active (phone opened while chat visible).
        /// </summary>
        private static bool _chatInputActive = false;

        /// <summary>
        /// Whether we currently hold the GameInput.IsTyping lock.
        /// </summary>
        private static bool _typingLockHeld = false;

        /// <summary>
        /// GameInput.IsTyping value captured before we locked it.
        /// </summary>
        private static bool _prevIsTyping = false;

        /// <summary>
        /// Frame counter used to throttle chat UI creation retries.
        /// </summary>
        private static int _uiRetryFrames = 0;

        /// <summary>
        /// Full chat history (rendered tail is shown in the window).
        /// </summary>
        private static readonly List<string> _lines = new List<string>();

        /// <summary>
        /// Queue of incoming chat lines received on the Archipelago background thread.
        /// </summary>
        private static readonly ConcurrentQueue<string> _incomingQueue = new ConcurrentQueue<string>();

        /// <summary>
        /// Sets whether we're in a game scene.
        /// </summary>
        public static void SetInGameScene(bool inGame)
        {
            _inGameScene = inGame;
            _wasPhoneOpen = false;
            _wasPauseMenuOpen = false;
            _chatInputActive = false;
            ReleaseTypingLock();

            if (!inGame && _inputField != null)
                _inputField.DeactivateInputField();

            if (_root != null)
                _root.SetActive(inGame);
        }

        /// <summary>
        /// Subscribe to Archipelago chat messages after a successful connection.
        /// </summary>
        public static void SubscribeToEvents(ArchipelagoSession session)
        {
            if (session == null)
            {
                MelonLogger.Warning("[Chat] Cannot subscribe - session is null");
                return;
            }

            if (_eventsSubscribed)
            {
                MelonLogger.Msg("[Chat] Already subscribed to chat events");
                return;
            }

            try
            {
                session.MessageLog.OnMessageReceived += OnArchipelagoMessageReceived;
                _eventsSubscribed = true;
                MelonLogger.Msg("[Chat] Subscribed to Archipelago chat events");
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Chat] Failed to subscribe to chat events: {ex.Message}");
            }
        }

        /// <summary>
        /// Unsubscribe from Archipelago chat messages.
        /// </summary>
        public static void UnsubscribeFromEvents(ArchipelagoSession session)
        {
            if (session == null || !_eventsSubscribed)
                return;

            try
            {
                session.MessageLog.OnMessageReceived -= OnArchipelagoMessageReceived;
                _eventsSubscribed = false;
                MelonLogger.Msg("[Chat] Unsubscribed from Archipelago chat events");
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Chat] Failed to unsubscribe from chat events: {ex.Message}");
            }
        }

        /// <summary>
        /// Process incoming chat messages and chat input on the main thread.
        /// Call this from Core.OnUpdate().
        /// </summary>
        public static void ProcessMainThreadQueue()
        {
            if (!_inGameScene)
                return;

            if (_uiRetryFrames > 0)
                _uiRetryFrames--;
            else
                EnsureUiCreated();

            // Re-assert the bottom pin one frame after the content was resized,
            // in case a layout pass moved it in between.
            if (_pinToBottomPending && _scrollRect != null && _contentRect != null && _viewportRect != null)
            {
                _pinToBottomPending = false;
                Canvas.ForceUpdateCanvases();
                PinContentToBottom();
                _stickToBottom = true;
            }

            int processed = 0;
            while (processed < MAX_MESSAGES_PER_BATCH && _incomingQueue.TryDequeue(out string line))
            {
                _lines.Add(line);
                processed++;
            }

            if (processed > 0)
            {
                while (_lines.Count > MAX_HISTORY)
                    _lines.RemoveAt(0);
                RefreshLog();
            }

            UpdatePauseMenuHandling();
            UpdateInputFocus();
            UpdateTypingLock();

            // Only let the chat log scroll while the phone is open - otherwise
            // movement keys (A/D) scroll the log while playing.
            if (_scrollRect != null)
                _scrollRect.enabled = _wasPhoneOpen;

            // Hard-lock the content horizontally: horizontal scrolling is disabled
            // on the ScrollRect, so force the left edge back every frame in case
            // anything else moved it (the log must never scroll sideways).
            ClampContentX();

            // Only the input field may capture clicks, and only while the phone is
            // open (chat typable) - every other chat graphic passes clicks through
            // to the game, so the panel never blocks the phone UI (e.g. inventory).
            if (_inputBg != null)
                _inputBg.raycastTarget = _chatInputActive;

            // Manual wheel scrolling: the viewport doesn't raycast (so clicks pass
            // through), which means the ScrollRect never sees wheel events - so
            // handle them here. Only while the phone is open and the cursor is over
            // the log, so the wheel isn't stolen from gameplay.
            if (_wasPhoneOpen && _contentRect != null && _viewportRect != null)
            {
                float wheel = Input.GetAxis("Mouse ScrollWheel");
                if (Mathf.Abs(wheel) > 0.0001f &&
                    RectTransformUtility.RectangleContainsScreenPoint(_viewportRect, Input.mousePosition))
                {
                    // Work in "bottom coordinate" space (content bottom relative to the
                    // viewport's own rect): 0 = newest visible at the bottom, negative =
                    // scrolled up towards the oldest. Delta-based, so pivot-agnostic.
                    Rect vr = _viewportRect.rect;
                    float contentH = _contentRect.rect.height;
                    Vector3[] corners = new Vector3[4];
                    _contentRect.GetWorldCorners(corners);
                    float bottom = _viewportRect.InverseTransformPoint(corners[0]).y - vr.min.y;
                    float hi = Mathf.Max(0f, vr.height - contentH); // bottom-pinned (newest)
                    float lo = Mathf.Min(0f, vr.height - contentH); // top-aligned (oldest)
                    float want = Mathf.Clamp(bottom - wheel * WHEEL_SCROLL_SPEED, lo, hi); // wheel up = older
                    float d = want - bottom;
                    if (Mathf.Abs(d) > 0.01f)
                    {
                        Vector2 p = _contentRect.anchoredPosition;
                        p.y += d;
                        _contentRect.anchoredPosition = p;
                    }
                    _stickToBottom = want >= hi - 0.01f;
                    _pinToBottomPending = false;
                }
            }

            bool enterDown = Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter);
            bool escapeDown = Input.GetKeyDown(KeyCode.Escape);
            bool tabDown = Input.GetKeyDown(KeyCode.Tab);

            if (_chatInputActive)
            {
                if (escapeDown)
                {
                    // While IsTyping is held the phone ignores Esc, so forward it:
                    // close the active phone app (back), or the phone itself.
                    ForwardEscapeToPhone();
                }
                else if (tabDown)
                {
                    // Same for Tab (TogglePhone): close the phone.
                    ClosePhone();
                }
                else if (enterDown && _inputField != null && _inputField.isFocused)
                {
                    SendAndClearInput();
                }
            }
        }

        /// <summary>
        /// Callback for InputField.onEndEdit. UGUI consumes Return as "submit"
        /// and deactivates the field, firing onEndEdit - send the message there
        /// too so Enter reliably sends regardless of update order. The empty-text
        /// guard makes sure the OnUpdate path and this path can't double-send.
        /// </summary>
        private static void OnInputEndEdit(string text)
        {
            if (!(Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)))
                return;

            if (_inputField != null && !string.IsNullOrWhiteSpace(text))
                SendChat(text.Trim());

            if (_inputField != null)
            {
                _inputField.text = "";
                FocusInput();
            }
        }

        /// <summary>
        /// Sends the current input field text (if any), clears it and refocuses.
        /// </summary>
        private static void SendAndClearInput()
        {
            string text = _inputField.text;
            if (!string.IsNullOrWhiteSpace(text))
                SendChat(text.Trim());

            _inputField.text = "";
            FocusInput();
        }

        /// <summary>
        /// Sends a chat message to the Archipelago room.
        /// </summary>
        public static void SendChat(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;

            var session = ConnectionHandler.CurrentSession;
            if (session == null || !(session.Socket?.Connected ?? false))
            {
                MelonLogger.Warning("[Chat] Cannot send - not connected to Archipelago");
                return;
            }

            try
            {
                session.Say(text);
                MelonLogger.Msg($"[Chat] Sent: {text}");
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Chat] Error sending message: {ex.Message}");
            }
        }

        /// <summary>
        /// The chat input is only typable while the phone is open: focus the
        /// field when the phone opens and release it when the phone closes.
        /// </summary>
        /// <summary>
        /// While the escape/pause menu is up, close the chat window (hide the
        /// panel and release the input) so it cannot block menu clicks.
        /// </summary>
        private static void UpdatePauseMenuHandling()
        {
            bool pauseOpen = IsPauseMenuOpen();
            if (pauseOpen == _wasPauseMenuOpen)
                return;

            _wasPauseMenuOpen = pauseOpen;

            if (pauseOpen)
            {
                _chatInputActive = false;
                ReleaseTypingLock();
                if (_inputField != null)
                    _inputField.DeactivateInputField();
                if (_panel != null)
                    _panel.SetActive(false);
            }
            else if (_panel != null)
            {
                _panel.SetActive(true);
            }
        }

        /// <summary>
        /// Checks whether the escape/pause menu is currently open.
        /// </summary>
        private static bool IsPauseMenuOpen()
        {
            try
            {
                if (Singleton<Il2CppScheduleOne.UI.PauseMenu>.InstanceExists)
                {
                    var pauseMenu = Singleton<Il2CppScheduleOne.UI.PauseMenu>.Instance;
                    return pauseMenu != null && pauseMenu.IsPaused;
                }
            }
            catch { }

            return false;
        }

        private static void UpdateInputFocus()
        {
            bool phoneOpen = IsPhoneOpen() && !IsPauseMenuOpen();
            if (phoneOpen == _wasPhoneOpen)
                return;

            _wasPhoneOpen = phoneOpen;

            if (phoneOpen)
            {
                _chatInputActive = true;
                FocusInput();
            }
            else
            {
                _chatInputActive = false;
                if (_inputField != null)
                    _inputField.DeactivateInputField();
            }
        }

        /// <summary>
        /// Holds the game's GameInput.IsTyping flag while the chat field is
        /// focused, so letter hotkeys (e.g. T for texts, which would close the
        /// phone) are not triggered while typing. Esc/Tab are forwarded manually
        /// instead (see ForwardEscapeToPhone / ClosePhone).
        /// </summary>
        private static void UpdateTypingLock()
        {
            bool wantLock = _chatInputActive && _inputField != null && _inputField.isFocused;

            if (wantLock && !_typingLockHeld)
            {
                _typingLockHeld = true;
                try
                {
                    _prevIsTyping = GameInput.IsTyping;
                    GameInput.IsTyping = true;
                }
                catch { }
            }
            else if (!wantLock)
            {
                ReleaseTypingLock();
            }
        }

        /// <summary>
        /// Releases the GameInput.IsTyping lock if held.
        /// </summary>
        private static void ReleaseTypingLock()
        {
            if (!_typingLockHeld)
                return;

            _typingLockHeld = false;
            try { GameInput.IsTyping = _prevIsTyping; } catch { }
        }

        /// <summary>
        /// Forwards an Escape keypress through the game's own exit-listener chain
        /// (the same dispatch GameInput performs when not typing, which is blocked
        /// while we hold IsTyping). The phone's listeners consume the action to go
        /// back one level (close the open app) and mark it used, so the phone
        /// itself only closes when no app consumed it - exactly one level per
        /// Escape press, like vanilla.
        /// </summary>
        private static void ForwardEscapeToPhone()
        {
            try
            {
                var action = new ExitAction(ExitType.Primary);

                var listeners = GameInput.exitListeners;
                for (int i = listeners.Count - 1; i >= 0; i--)
                {
                    var listener = listeners[i];
                    if (listener != null && listener.listenerFunction != null)
                        listener.listenerFunction.Invoke(action);
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Chat] Error forwarding Escape: {ex.Message}");
            }
        }

        /// <summary>
        /// Closes the phone through the game's own gameplay menu close path
        /// (restores cursor, movement, look, etc.).
        /// </summary>
        private static void ClosePhone()
        {
            try
            {
                if (Singleton<Il2CppScheduleOne.UI.GameplayMenu>.InstanceExists)
                {
                    var menu = Singleton<Il2CppScheduleOne.UI.GameplayMenu>.Instance;
                    if (menu != null && menu.IsOpen)
                        menu.Close();
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Chat] Error closing phone: {ex.Message}");
            }
        }

        /// <summary>
        /// Checks whether the player's phone is currently open.
        /// </summary>
        private static bool IsPhoneOpen()
        {
            try
            {
                if (PlayerSingleton<Phone>.InstanceExists)
                {
                    var phone = PlayerSingleton<Phone>.Instance;
                    return phone != null && phone.IsOpen;
                }
            }
            catch { }

            return false;
        }

        /// <summary>
        /// Focuses the chat input field so the player can type immediately.
        /// </summary>
        private static void FocusInput()
        {
            if (_inputField == null)
                return;

            _inputField.ActivateInputField();
            _inputField.Select();
        }

        /// <summary>
        /// Called when any Archipelago log message is received (background thread).
        /// Queues chat, item send (unlocks/hints), server chat and command result
        /// messages for display in the chat window.
        /// </summary>
        private static void OnArchipelagoMessageReceived(LogMessage message)
        {
            try
            {
                if (message is ChatLogMessage chat)
                {
                    string sender = "Unknown";
                    if (chat.IsActivePlayer)
                    {
                        sender = "You";
                    }
                    else if (chat.Player != null)
                    {
                        if (!string.IsNullOrEmpty(chat.Player.Alias))
                            sender = chat.Player.Alias;
                        else if (!string.IsNullOrEmpty(chat.Player.Name))
                            sender = chat.Player.Name;
                    }

                    _incomingQueue.Enqueue($"[{sender}] {chat.Message}");
                }
                else if (message is ServerChatLogMessage serverChat)
                {
                    string text = GetMessageText(serverChat);
                    if (!string.IsNullOrEmpty(text))
                        _incomingQueue.Enqueue(text);
                    else if (!string.IsNullOrEmpty(serverChat.Message))
                        _incomingQueue.Enqueue(serverChat.Message);
                }
                else if (message is ItemSendLogMessage itemSend)
                {
                    // Item sends cover unlocks and hints (HintItemSendLogMessage
                    // and ItemCheatLogMessage derive from ItemSendLogMessage).
                    string text = GetMessageText(itemSend);
                    if (!string.IsNullOrEmpty(text))
                        _incomingQueue.Enqueue(text);
                }
                else if (message is CommandResultLogMessage || message is AdminCommandResultLogMessage)
                {
                    // Results of Archipelago commands (e.g. !hint, !missing).
                    string text = GetMessageText(message);
                    if (!string.IsNullOrEmpty(text))
                        _incomingQueue.Enqueue(text);
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Chat] Error processing chat message: {ex.Message}");
            }
        }

        /// <summary>
        /// Converts a LogMessage to its readable text by joining its parts.
        /// </summary>
        private static string GetMessageText(LogMessage message)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                foreach (var part in message.Parts)
                {
                    sb.Append(part.Text);
                }
                return sb.ToString();
            }
            catch
            {
                return message?.ToString() ?? "";
            }
        }

        /// <summary>
        /// Re-renders the whole chat history into the scrollable log and keeps
        /// the view pinned to the bottom unless the user scrolled up.
        /// </summary>
        private static void RefreshLog()
        {
            if (_logText == null || _contentRect == null || _scrollRect == null || _viewportRect == null)
                return;

            try
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < _lines.Count; i++)
                {
                    if (sb.Length > 0)
                        sb.Append('\n');
                    sb.Append(_lines[i]);
                }
                _logText.text = sb.ToString();

                // Set the content width first so the wrap measurement below uses
                // the exact width the text will actually be rendered at.
                float w = ContentWidth();
                float viewportHeight = _viewportRect.rect.height;
                _contentRect.sizeDelta = new Vector2(w, Mathf.Max(viewportHeight, _contentRect.sizeDelta.y));
                Canvas.ForceUpdateCanvases();

                float preferred = 0f;
                try { preferred = _logText.preferredHeight; }
                catch { preferred = 0f; }
                if (preferred <= 0f)
                    preferred = (_lines.Count + 1) * 18f; // fallback: ~18px per 14pt line
                float contentHeight = Mathf.Max(viewportHeight, preferred + 4f);
                _contentRect.sizeDelta = new Vector2(w, contentHeight);

                Canvas.ForceUpdateCanvases();
                ClampContentX(); // keep the content clear of the scrollbar on the right
                if (_stickToBottom)
                {
                    PinContentToBottom();
                    _pinToBottomPending = true; // re-asserted next frame, after layout
                    Rect vr = _viewportRect.rect;
                    Vector3[] dbgCorners = new Vector3[4];
                    _contentRect.GetWorldCorners(dbgCorners);
                    Vector3 bl = _viewportRect.InverseTransformPoint(dbgCorners[0]);
                    MelonLogger.Msg($"[Chat] dbg: lines={_lines.Count} w={w:F1} viewH={vr.height:F1} pref={preferred:F1} contentH={contentHeight:F1} textRect={_logText.rectTransform.rect} contentRect={_contentRect.rect} viewRect={vr} pos={_contentRect.anchoredPosition} blLocal=({bl.x:F1},{bl.y:F1})");
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Chat] Error refreshing chat log: {ex.Message}");
            }
        }

        /// <summary>
        /// Tracks whether the user has scrolled away from the bottom of the log.
        /// Only meaningful while the content overflows the viewport; when it fits,
        /// normalizedPosition clamps to the top and must not clear the stick flag.
        /// </summary>
        private static void OnScrollChanged(Vector2 pos)
        {
            // Ignore position changes caused by our own resize/pin below.
            if (_pinToBottomPending)
                return;
            if (_contentRect != null && _viewportRect != null &&
                _contentRect.rect.height > _viewportRect.rect.height + 1f)
            {
                _stickToBottom = pos.y <= 0.01f;
            }
        }

        /// <summary>
        /// Width the log content should have: viewport width minus a left margin
        /// and the scrollbar on the right, so wrapped text always fits.
        /// </summary>
        private static float ContentWidth()
        {
            float viewW = _viewportRect != null ? _viewportRect.rect.width : 380f;
            return Mathf.Max(120f, viewW - 24f);
        }

        /// <summary>
        /// Moves the scroll content so its bottom edge aligns with the viewport
        /// bottom, i.e. the newest chat lines are the ones visible. Works as a
        /// positional delta measured in viewport space, so it doesn't depend on
        /// the content's anchor/pivot configuration.
        /// </summary>
        private static void PinContentToBottom()
        {
            if (_contentRect == null || _viewportRect == null)
                return;
            Rect vr = _viewportRect.rect;
            float contentH = _contentRect.rect.height;
            Vector3[] corners = new Vector3[4];
            _contentRect.GetWorldCorners(corners);
            // corner[0] is the bottom-left; express it relative to the viewport's own
            // rect so the math is correct no matter what pivot the viewport has
            float bottom = _viewportRect.InverseTransformPoint(corners[0]).y - vr.min.y; // 0 = viewport bottom
            float want = Mathf.Max(0f, vr.height - contentH); // 0 = flush with the viewport bottom
            float d = want - bottom;
            if (Mathf.Abs(d) > 0.01f)
            {
                Vector2 p = _contentRect.anchoredPosition;
                p.y += d;
                _contentRect.anchoredPosition = p;
            }
        }

        /// <summary>
        /// Forces the content's left edge to sit a few pixels inside the viewport's
        /// left edge, measured as a positional delta in viewport space (independent
        /// of anchor/pivot configuration), so the log can never drift sideways.
        /// </summary>
        private static void ClampContentX()
        {
            if (_contentRect == null || _viewportRect == null)
                return;
            Rect vr = _viewportRect.rect;
            Vector3[] corners = new Vector3[4];
            _contentRect.GetWorldCorners(corners);
            // corner[0] is the bottom-left; express it relative to the viewport's own
            // rect so the math is correct no matter what pivot the viewport has
            float left = _viewportRect.InverseTransformPoint(corners[0]).x - vr.min.x; // 0 = viewport left edge
            float d = 4f - left; // 4px margin, clear of the panel edge
            if (Mathf.Abs(d) > 0.01f)
            {
                Vector2 p = _contentRect.anchoredPosition;
                p.x += d;
                _contentRect.anchoredPosition = p;
            }
        }

        /// <summary>
        /// Creates the overlay canvas and chat UI once, when first needed in a game scene.
        /// </summary>
        private static void EnsureUiCreated()
        {
            if (_root != null)
                return;

            try
            {
                _root = new GameObject("NarcopelagoChatRoot");
                UnityEngine.Object.DontDestroyOnLoad(_root);

                Canvas canvas = _root.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 1000;

                CanvasScaler scaler = _root.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920, 1080);

                _root.AddComponent<GraphicRaycaster>();

                if (UnityEngine.Object.FindObjectOfType<EventSystem>() == null)
                {
                    GameObject eventSystemGO = new GameObject("NarcopelagoChatEventSystem");
                    UnityEngine.Object.DontDestroyOnLoad(eventSystemGO);
                    eventSystemGO.AddComponent<EventSystem>();
                    eventSystemGO.AddComponent<StandaloneInputModule>();
                }

                BuildChatPanel(_root.transform);

                _root.SetActive(_inGameScene);
                MelonLogger.Msg("[Chat] Chat UI created");
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Chat] Failed to create chat UI: {ex}");
                if (_root != null)
                {
                    UnityEngine.Object.Destroy(_root);
                    _root = null;
                    _panel = null;
                    _logText = null;
                    _inputField = null;
                    _inputBg = null;
                    _scrollRect = null;
                    _viewportRect = null;
                    _contentRect = null;
                }
                _uiRetryFrames = 120; // ~2 seconds before retrying
                return;
            }

            // Render any history that arrived before the UI existed (outside the
            // creation try/catch so a layout hiccup can't kill the whole UI).
            try
            {
                RefreshLog();
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Chat] Failed to render initial chat log: {ex.Message}");
            }
        }

        /// <summary>
        /// Builds the always-visible chat window panel (log + input).
        /// </summary>
        private static void BuildChatPanel(Transform parent)
        {
            _panel = new GameObject("ChatPanel");
            _panel.transform.SetParent(parent, false);

            Image bg = _panel.AddComponent<Image>();
            bg.color = new Color(0.08f, 0.08f, 0.1f, 0.85f);
            bg.raycastTarget = false; // let clicks pass through the panel

            RectTransform panelRect = _panel.GetComponent<RectTransform>();
            panelRect.anchorMin = new Vector2(0f, 0f);
            panelRect.anchorMax = new Vector2(0f, 0f);
            panelRect.pivot = new Vector2(0f, 0f);
            panelRect.anchoredPosition = new Vector2(20f, 20f);
            panelRect.sizeDelta = new Vector2(400f, 200f);

            GameObject titleGO = new GameObject("Title");
            titleGO.transform.SetParent(_panel.transform, false);
            Text title = titleGO.AddComponent<Text>();
            title.text = "Archipelago Chat";
            title.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            title.fontSize = 18;
            title.fontStyle = FontStyle.Bold;
            title.alignment = TextAnchor.MiddleLeft;
            title.color = new Color(0.4f, 0.8f, 1f);
            title.raycastTarget = false;
            RectTransform titleRect = title.GetComponent<RectTransform>();
            titleRect.anchorMin = new Vector2(0f, 1f);
            titleRect.anchorMax = new Vector2(1f, 1f);
            titleRect.pivot = new Vector2(0f, 1f);
            titleRect.offsetMin = new Vector2(10f, -28f);
            titleRect.offsetMax = new Vector2(-10f, -4f);

            // Scrollable log: viewport (RectMask2D + ScrollRect) containing the
            // content Text; scrollbar along the right edge of the log area.
            GameObject viewportGO = new GameObject("ChatLogViewport");
            viewportGO.transform.SetParent(_panel.transform, false);
            Image viewportImg = viewportGO.AddComponent<Image>();
            viewportImg.color = new Color(0f, 0f, 0f, 0f); // invisible
            viewportImg.raycastTarget = false; // wheel scrolling is handled manually; clicks must pass through
            viewportGO.AddComponent<RectMask2D>();
            _scrollRect = viewportGO.AddComponent<ScrollRect>();
            _viewportRect = viewportGO.GetComponent<RectTransform>();
            _viewportRect.anchorMin = new Vector2(0f, 0f);
            _viewportRect.anchorMax = new Vector2(1f, 1f);
            _viewportRect.offsetMin = new Vector2(10f, 40f);
            _viewportRect.offsetMax = new Vector2(-10f, -32f);

            GameObject contentGO = new GameObject("ChatLogContent");
            contentGO.transform.SetParent(viewportGO.transform, false);
            _contentRect = contentGO.AddComponent<RectTransform>(); // plain GameObject has no RectTransform until one is added
            // Fixed width (not stretched) so preferredHeight wraps text correctly
            // even before the first layout pass.
            _contentRect.anchorMin = new Vector2(0f, 1f);
            _contentRect.anchorMax = new Vector2(0f, 1f);
            _contentRect.pivot = new Vector2(0.5f, 1f);
            _contentRect.sizeDelta = new Vector2(CONTENT_WIDTH, 0f);
            _contentRect.anchoredPosition = new Vector2(190f, 0f); // centered in the 380px viewport, clear of the scrollbar

            // The log text lives on its OWN child GameObject of the content - if the
            // Text were on the content GameObject itself, configuring the text rect
            // would reconfigure the content rect (same RectTransform) and break the
            // fixed content width. Text stretches across the full content width (so
            // wrapping matches the measured height), top-left anchored, overflow down.
            GameObject logTextGO = new GameObject("ChatLogText");
            logTextGO.transform.SetParent(contentGO.transform, false);
            _logText = logTextGO.AddComponent<Text>();
            _logText.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            _logText.fontSize = 14;
            _logText.alignment = TextAnchor.UpperLeft;
            _logText.color = Color.white;
            _logText.horizontalOverflow = HorizontalWrapMode.Wrap;
            _logText.verticalOverflow = VerticalWrapMode.Overflow;
            _logText.supportRichText = false;
            _logText.raycastTarget = false;
            // Stretch over the whole content rect (a zero-height rect can end up
            // rendering nothing); UpperLeft alignment puts the text at the top.
            RectTransform textRect = logTextGO.GetComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.pivot = new Vector2(0f, 1f);
            textRect.offsetMin = Vector2.zero;
            textRect.offsetMax = Vector2.zero;

            _scrollRect.content = _contentRect;
            _scrollRect.viewport = _viewportRect;
            _scrollRect.horizontal = false;
            _scrollRect.vertical = true;
            _scrollRect.movementType = ScrollRect.MovementType.Clamped;
            _scrollRect.onValueChanged.AddListener((UnityAction<Vector2>)OnScrollChanged);

            GameObject scrollbarGO = new GameObject("ChatScrollbar");
            scrollbarGO.transform.SetParent(_panel.transform, false);
            Image scrollbarBg = scrollbarGO.AddComponent<Image>();
            scrollbarBg.color = new Color(0f, 0f, 0f, 0.3f);
            scrollbarBg.raycastTarget = false; // indicator only; clicks must pass through
            RectTransform scrollbarRect = scrollbarGO.GetComponent<RectTransform>();
            scrollbarRect.anchorMin = new Vector2(1f, 0f);
            scrollbarRect.anchorMax = new Vector2(1f, 1f);
            scrollbarRect.offsetMin = new Vector2(-18f, 40f);
            scrollbarRect.offsetMax = new Vector2(-10f, -32f);

            GameObject handleGO = new GameObject("Handle");
            handleGO.transform.SetParent(scrollbarGO.transform, false);
            Image handleImg = handleGO.AddComponent<Image>();
            handleImg.color = new Color(1f, 1f, 1f, 0.35f);
            handleImg.raycastTarget = false;
            RectTransform handleRect = handleGO.GetComponent<RectTransform>();
            handleRect.anchorMin = Vector2.zero;
            handleRect.anchorMax = Vector2.one;
            handleRect.offsetMin = Vector2.zero;
            handleRect.offsetMax = Vector2.zero;

            Scrollbar scrollbar = scrollbarGO.AddComponent<Scrollbar>();
            scrollbar.handleRect = handleRect;
            scrollbar.targetGraphic = handleImg;
            scrollbar.direction = Scrollbar.Direction.BottomToTop;
            _scrollRect.verticalScrollbar = scrollbar;

            GameObject inputGO = new GameObject("ChatInput");
            inputGO.transform.SetParent(_panel.transform, false);
            Image inputBg = inputGO.AddComponent<Image>();
            inputBg.color = new Color(0.15f, 0.15f, 0.18f, 1f);
            inputBg.raycastTarget = false; // toggled per-frame: only while the phone is open
            _inputBg = inputBg;
            _inputField = inputGO.AddComponent<InputField>();
            _inputField.lineType = InputField.LineType.SingleLine;
            RectTransform inputRect = inputGO.GetComponent<RectTransform>();
            inputRect.anchorMin = new Vector2(0f, 0f);
            inputRect.anchorMax = new Vector2(1f, 0f);
            inputRect.pivot = new Vector2(0f, 0f);
            inputRect.offsetMin = new Vector2(10f, 8f);
            inputRect.offsetMax = new Vector2(-10f, 36f);

            GameObject placeholderGO = new GameObject("Placeholder");
            placeholderGO.transform.SetParent(inputGO.transform, false);
            Text placeholder = placeholderGO.AddComponent<Text>();
            placeholder.text = "Open your phone to type - Enter sends (e.g. !hint)";
            placeholder.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            placeholder.fontSize = 14;
            placeholder.color = new Color(1f, 1f, 1f, 0.4f);
            placeholder.alignment = TextAnchor.MiddleLeft;
            placeholder.raycastTarget = false;
            RectTransform placeholderRect = placeholder.GetComponent<RectTransform>();
            placeholderRect.anchorMin = Vector2.zero;
            placeholderRect.anchorMax = Vector2.one;
            placeholderRect.offsetMin = new Vector2(8f, 0f);
            placeholderRect.offsetMax = new Vector2(-8f, 0f);

            GameObject textGO = new GameObject("Text");
            textGO.transform.SetParent(inputGO.transform, false);
            Text inputText = textGO.AddComponent<Text>();
            inputText.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            inputText.fontSize = 14;
            inputText.color = Color.white;
            inputText.alignment = TextAnchor.MiddleLeft;
            inputText.raycastTarget = false;
            RectTransform inputTextRect = inputText.GetComponent<RectTransform>();
            inputTextRect.anchorMin = Vector2.zero;
            inputTextRect.anchorMax = Vector2.one;
            inputTextRect.offsetMin = new Vector2(8f, 0f);
            inputTextRect.offsetMax = new Vector2(-8f, 0f);

            _inputField.textComponent = inputText;
            _inputField.placeholder = placeholder;
            _inputField.onEndEdit.AddListener((UnityAction<string>)OnInputEndEdit);
        }
    }
}
