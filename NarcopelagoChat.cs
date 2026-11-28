using Archipelago.MultiClient.Net;
using Archipelago.MultiClient.Net.MessageLog.Messages;
using Il2CppScheduleOne;
using Il2CppScheduleOne.Cutscenes;
using Il2CppScheduleOne.DevUtilities;
using Il2CppScheduleOne.PlayerScripts;
using Il2CppScheduleOne.PlayerTasks;
using Il2CppScheduleOne.UI.Phone;
using MelonLoader;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Narcopelago
{
    /// <summary>
    /// In-game chat window connected to the Archipelago room chat.
    /// Press Enter while playing (not on phone, not using a station, not in a
    /// cutscene, not wanted) to open the window. Type and press Enter to send,
    /// Escape to close.
    /// </summary>
    public static class NarcopelagoChat
    {
        /// <summary>
        /// Maximum number of chat lines kept in history.
        /// </summary>
        private const int MAX_HISTORY = 200;

        /// <summary>
        /// Maximum number of lines rendered in the chat log at once.
        /// </summary>
        private const int MAX_VISIBLE_LINES = 12;

        /// <summary>
        /// Maximum incoming messages processed per frame.
        /// </summary>
        private const int MAX_MESSAGES_PER_BATCH = 20;

        /// <summary>
        /// How often (in frames) the cutscene scan runs. FindObjectsOfType is
        /// expensive, so it is throttled instead of running every frame.
        /// </summary>
        private const int CUTSCENE_CHECK_INTERVAL_FRAMES = 15;

        /// <summary>
        /// Frame counter for the throttled cutscene scan.
        /// </summary>
        private static int _cutsceneCheckCounter = 0;

        /// <summary>
        /// Whether we currently hold the gameplay input lock (chat window open).
        /// </summary>
        private static bool _inputLocked = false;

        /// <summary>
        /// GameInput.IsTyping value captured before we locked it.
        /// </summary>
        private static bool _prevIsTyping = false;

        /// <summary>
        /// PlayerMovement.CanMove value captured before we locked it.
        /// </summary>
        private static bool _prevCanMove = true;

        /// <summary>
        /// PlayerMovement.CanJump value captured before we locked it.
        /// </summary>
        private static bool _prevCanJump = true;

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
        /// The chat window panel.
        /// </summary>
        private static GameObject _panel = null;

        /// <summary>
        /// Small "Press Enter to chat" hint shown while the window is closed.
        /// </summary>
        private static GameObject _hint = null;

        /// <summary>
        /// The chat log text component.
        /// </summary>
        private static Text _logText = null;

        /// <summary>
        /// The chat message input field.
        /// </summary>
        private static InputField _inputField = null;

        /// <summary>
        /// Whether the chat window is currently open.
        /// </summary>
        private static bool _isOpen = false;

        /// <summary>
        /// Full chat history (rendered tail is shown in the window).
        /// </summary>
        private static readonly List<string> _lines = new List<string>();

        /// <summary>
        /// Queue of incoming chat lines received on the Archipelago background thread.
        /// </summary>
        private static readonly ConcurrentQueue<string> _incomingQueue = new ConcurrentQueue<string>();

        /// <summary>
        /// Frame counter used to throttle chat UI creation retries.
        /// </summary>
        private static int _uiRetryFrames = 0;

        /// <summary>
        /// Sets whether we're in a game scene.
        /// </summary>
        public static void SetInGameScene(bool inGame)
        {
            _inGameScene = inGame;

            if (!inGame)
            {
                CloseChat();
                if (_root != null)
                    _root.SetActive(false);
            }
            else if (_root != null)
            {
                _root.SetActive(true);
            }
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
        /// Process incoming chat messages and chat window input on the main thread.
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

            bool enterDown = Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter);
            bool escapeDown = Input.GetKeyDown(KeyCode.Escape);

            if (!_isOpen)
            {
                if (enterDown && CanOpenChat())
                    OpenChat();
            }
            else
            {
                if (escapeDown)
                {
                    CloseChat();
                }
                else if (enterDown)
                {
                    string text = _inputField != null ? _inputField.text : null;
                    if (!string.IsNullOrWhiteSpace(text))
                        SendChat(text.Trim());

                    if (_inputField != null)
                    {
                        _inputField.text = "";
                        FocusInput();
                    }
                }
            }

            if (_hint != null)
                _hint.SetActive(!_isOpen && CanOpenChat());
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
        /// Called when any Archipelago log message is received (background thread).
        /// Queues chat messages for display in the chat window.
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
                    if (!string.IsNullOrEmpty(serverChat.Message))
                        _incomingQueue.Enqueue(serverChat.Message);
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Chat] Error processing chat message: {ex.Message}");
            }
        }

        /// <summary>
        /// Whether the chat window can be opened right now: in game, connected,
        /// and not blocked (phone, station, cutscene, wanted).
        /// </summary>
        private static bool CanOpenChat()
        {
            if (!_inGameScene)
                return false;

            if (!IsConnected())
                return false;

            if (IsBlocked())
                return false;

            return true;
        }

        /// <summary>
        /// Checks if we're currently connected to Archipelago.
        /// </summary>
        private static bool IsConnected()
        {
            var session = ConnectionHandler.CurrentSession;
            if (session == null)
                return false;

            try
            {
                return session.Socket?.Connected ?? false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Checks whether the player is currently in a state where the chat window
        /// should not open: looking at the phone, using a station, in a cutscene,
        /// or wanted by the police.
        /// </summary>
        private static bool IsBlocked()
        {
            try
            {
                if (PlayerSingleton<Phone>.InstanceExists)
                {
                    var phone = PlayerSingleton<Phone>.Instance;
                    if (phone != null && phone.IsOpen)
                        return true;
                }
            }
            catch { }

            var player = Player.Local;
            if (player == null)
                return true;

            try
            {
                var crimeData = player.CrimeData;
                if (crimeData != null && crimeData.CurrentPursuitLevel != PlayerCrimeData.EPursuitLevel.None)
                    return true;
            }
            catch { }

            try
            {
                if (Singleton<TaskManager>.InstanceExists)
                {
                    var taskManager = Singleton<TaskManager>.Instance;
                    if (taskManager != null && taskManager.IsTaskActive)
                        return true;
                }
            }
            catch { }

            if (_cutsceneCheckCounter++ >= CUTSCENE_CHECK_INTERVAL_FRAMES)
            {
                _cutsceneCheckCounter = 0;
                try
                {
                    var cutscenes = UnityEngine.Object.FindObjectsOfType<Cutscene>();
                    if (cutscenes != null)
                    {
                        for (int i = 0; i < cutscenes.Length; i++)
                        {
                            var cutscene = cutscenes[i];
                            if (cutscene != null && cutscene.IsPlaying)
                                return true;
                        }
                    }
                }
                catch { }
            }

            return false;
        }

        /// <summary>
        /// Opens the chat window and focuses the input field.
        /// </summary>
        private static void OpenChat()
        {
            if (_panel == null)
                return;

            _isOpen = true;
            _panel.SetActive(true);
            if (_hint != null)
                _hint.SetActive(false);
            RefreshLog();
            FocusInput();
            LockGameInput();
            MelonLogger.Msg("[Chat] Chat window opened");
        }

        /// <summary>
        /// Closes the chat window.
        /// </summary>
        private static void CloseChat()
        {
            _isOpen = false;
            if (_panel != null)
                _panel.SetActive(false);
            if (_inputField != null)
                _inputField.DeactivateInputField();
            UnlockGameInput();
        }

        /// <summary>
        /// Locks gameplay input while the chat window is open so keystrokes go
        /// to the chat field instead of the game (jump, movement, etc.).
        /// Sets the game's own GameInput.IsTyping flag (which the game already
        /// checks for buttons and movement axes) and disables move/jump/look.
        /// </summary>
        private static void LockGameInput()
        {
            if (_inputLocked)
                return;
            _inputLocked = true;

            try
            {
                _prevIsTyping = GameInput.IsTyping;
                GameInput.IsTyping = true;
            }
            catch { }

            try
            {
                if (PlayerSingleton<PlayerMovement>.InstanceExists)
                {
                    var movement = PlayerSingleton<PlayerMovement>.Instance;
                    if (movement != null)
                    {
                        _prevCanMove = movement.CanMove;
                        _prevCanJump = movement.CanJump;
                        movement.CanMove = false;
                        movement.CanJump = false;
                    }
                }
            }
            catch { }

            try
            {
                if (PlayerSingleton<PlayerCamera>.InstanceExists)
                    PlayerSingleton<PlayerCamera>.Instance?.SetCanLook(false);
            }
            catch { }
        }

        /// <summary>
        /// Releases the gameplay input lock taken by LockGameInput.
        /// </summary>
        private static void UnlockGameInput()
        {
            if (!_inputLocked)
                return;
            _inputLocked = false;

            try { GameInput.IsTyping = _prevIsTyping; } catch { }

            try
            {
                if (PlayerSingleton<PlayerMovement>.InstanceExists)
                {
                    var movement = PlayerSingleton<PlayerMovement>.Instance;
                    if (movement != null)
                    {
                        movement.CanMove = _prevCanMove;
                        movement.CanJump = _prevCanJump;
                    }
                }
            }
            catch { }

            try
            {
                if (PlayerSingleton<PlayerCamera>.InstanceExists)
                    PlayerSingleton<PlayerCamera>.Instance?.SetCanLook(true);
            }
            catch { }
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
        /// Re-renders the chat log from history (shows the most recent lines).
        /// </summary>
        private static void RefreshLog()
        {
            if (_logText == null)
                return;

            int start = Math.Max(0, _lines.Count - MAX_VISIBLE_LINES);
            StringBuilder sb = new StringBuilder();
            for (int i = start; i < _lines.Count; i++)
            {
                if (sb.Length > 0)
                    sb.Append('\n');
                sb.Append(_lines[i]);
            }

            _logText.text = sb.ToString();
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
                BuildHint(_root.transform);

                _root.SetActive(_inGameScene);
                MelonLogger.Msg("[Chat] Chat UI created");
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Chat] Failed to create chat UI: {ex.Message}");
                if (_root != null)
                {
                    UnityEngine.Object.Destroy(_root);
                    _root = null;
                    _panel = null;
                    _hint = null;
                    _logText = null;
                    _inputField = null;
                }
                _uiRetryFrames = 120; // ~2 seconds before retrying
            }
        }

        /// <summary>
        /// Builds the chat window panel (log + input), initially hidden.
        /// </summary>
        private static void BuildChatPanel(Transform parent)
        {
            _panel = new GameObject("ChatPanel");
            _panel.transform.SetParent(parent, false);

            Image bg = _panel.AddComponent<Image>();
            bg.color = new Color(0.08f, 0.08f, 0.1f, 0.85f);

            RectTransform panelRect = _panel.GetComponent<RectTransform>();
            panelRect.anchorMin = new Vector2(0f, 0f);
            panelRect.anchorMax = new Vector2(0f, 0f);
            panelRect.pivot = new Vector2(0f, 0f);
            panelRect.anchoredPosition = new Vector2(20f, 20f);
            panelRect.sizeDelta = new Vector2(540f, 320f);

            GameObject titleGO = new GameObject("Title");
            titleGO.transform.SetParent(_panel.transform, false);
            Text title = titleGO.AddComponent<Text>();
            title.text = "Archipelago Chat";
            title.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            title.fontSize = 18;
            title.fontStyle = FontStyle.Bold;
            title.alignment = TextAnchor.MiddleLeft;
            title.color = new Color(0.4f, 0.8f, 1f);
            RectTransform titleRect = title.GetComponent<RectTransform>();
            titleRect.anchorMin = new Vector2(0f, 1f);
            titleRect.anchorMax = new Vector2(1f, 1f);
            titleRect.pivot = new Vector2(0f, 1f);
            titleRect.offsetMin = new Vector2(10f, -28f);
            titleRect.offsetMax = new Vector2(-10f, -4f);

            GameObject logGO = new GameObject("ChatLog");
            logGO.transform.SetParent(_panel.transform, false);
            _logText = logGO.AddComponent<Text>();
            _logText.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            _logText.fontSize = 15;
            _logText.alignment = TextAnchor.UpperLeft;
            _logText.color = Color.white;
            _logText.horizontalOverflow = HorizontalWrapMode.Wrap;
            _logText.verticalOverflow = VerticalWrapMode.Truncate;
            _logText.supportRichText = false;
            RectTransform logRect = _logText.GetComponent<RectTransform>();
            logRect.anchorMin = new Vector2(0f, 0f);
            logRect.anchorMax = new Vector2(1f, 1f);
            logRect.offsetMin = new Vector2(10f, 44f);
            logRect.offsetMax = new Vector2(-10f, -32f);

            GameObject inputGO = new GameObject("ChatInput");
            inputGO.transform.SetParent(_panel.transform, false);
            Image inputBg = inputGO.AddComponent<Image>();
            inputBg.color = new Color(0.15f, 0.15f, 0.18f, 1f);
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
            placeholder.text = "Type a message... (Enter to send, Esc to close)";
            placeholder.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            placeholder.fontSize = 14;
            placeholder.color = new Color(1f, 1f, 1f, 0.4f);
            placeholder.alignment = TextAnchor.MiddleLeft;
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
            RectTransform inputTextRect = inputText.GetComponent<RectTransform>();
            inputTextRect.anchorMin = Vector2.zero;
            inputTextRect.anchorMax = Vector2.one;
            inputTextRect.offsetMin = new Vector2(8f, 0f);
            inputTextRect.offsetMax = new Vector2(-8f, 0f);

            _inputField.textComponent = inputText;
            _inputField.placeholder = placeholder;

            _panel.SetActive(false);
        }

        /// <summary>
        /// Builds the small hint label shown while the chat window is closed.
        /// </summary>
        private static void BuildHint(Transform parent)
        {
            _hint = new GameObject("ChatHint");
            _hint.transform.SetParent(parent, false);

            Text hintText = _hint.AddComponent<Text>();
            hintText.text = "Press Enter for Archipelago chat";
            hintText.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            hintText.fontSize = 14;
            hintText.alignment = TextAnchor.LowerLeft;
            hintText.color = new Color(1f, 1f, 1f, 0.6f);

            RectTransform hintRect = hintText.GetComponent<RectTransform>();
            hintRect.anchorMin = new Vector2(0f, 0f);
            hintRect.anchorMax = new Vector2(0f, 0f);
            hintRect.pivot = new Vector2(0f, 0f);
            hintRect.anchoredPosition = new Vector2(20f, 4f);
            hintRect.sizeDelta = new Vector2(300f, 20f);

            _hint.SetActive(false);
        }
    }
}
