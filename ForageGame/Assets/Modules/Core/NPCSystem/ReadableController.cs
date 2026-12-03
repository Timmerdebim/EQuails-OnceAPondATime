using System.Collections.Generic;
using System.Linq;
using TDK.ItemSystem;
using TDK.ItemSystem.Inventory;
using UnityEngine;
using UnityEngine.Events;

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.U2D.Animation;
using TDK.PlayerSystem;
using TDK.ItemSystem.Types;
using TDK.SaveSystem;
using TDK.InteractionSystem;
using AudioIntegration;
using FMODUnity;

namespace NPC
{
    /// <summary>
    /// A Readable is a special type of NPC that is 'attached' to something that is already interactable.
    /// Mostly used for things like signs, flavor dialogue stuff
    /// But importantly, also Grimble's wall.
    /// 
    /// A Readable is a singular component on a single location, rather than NpcController which holds mutliple NpcLocations.
    /// So its basically an NpcController and NpcLocation combined into one
    /// </summary>

    public class ReadableController : MonoBehaviour, ISaveable, ILoadable
    {

        [Header("Dialogue Data")]
        [SerializeField] public DialogueSpeakerType character;
        [SerializeField] private TextAsset _sourceFile;
        [SerializeField] private DialogueParser parser;

        [SerializeField] private ReadableDialogueDatabase _database;

        [Header("References")]
        [SerializeField] private DialogueReferences dialogueReferences;

        [Header("Current State")]
        // [SerializeField] private bool isEnabled = true;
        [SerializeField] private ReadableStage _activeStage;
        [SerializeField] private int _lineIndex = 0;
        [SerializeField] private int _lastCompletedStageIndex = -1; //replaces the hashset, which was redundant and clogs up the save file

        private bool isDialogueActive = false;
        private bool isTyping = false;
        private CancellationTokenSource textCtxSource;
        private Task currentTypingTask;

        [Header("Dialogue display settings")]
        [Tooltip("Mostly for Wizard Rock. Leave empty to use player's")]
        [SerializeField] private DialogueBox thinkingBox;
        [SerializeField] private bool thinkingBoxFacesRight = true;
        [Tooltip("character count -> syllable count. Clamped between 1 and 10")]
        [SerializeField] private AnimationCurve syllableCountCurve;

        [SerializeField] private float shortMessageDuration = 2000f;

        //Public getter, TODO: unused publicly?
        public bool MessageRead { get; private set; } = false;

        [SerializeField] private Interactable _interactable;

        [SerializeField] private StoryFlag FlagToSetAfterDialogue = null;

        [SerializeField] private UnityEvent actionToTriggerAfterDialogue = null;

        [SerializeField] private PopupTextbox statusIndicator;

        [Tooltip("For readables that are one-time readables (i.e. use main dialogue) but are not mandatory")]
        [SerializeField] private bool showsExclamationMark = true; 
        [SerializeField] private bool _debugMode = false;

        private bool isBeingDisabled = false; //insane stupid bullshit hack to not have the popup thing pop up when being disabled

        void OnEnable()
        {
            StoryFlagManager.onFlagAdded += OnNewStoryFlag;
            StoryFlagManager.onTimePassing += OnTimePassing;
            InventoryController.onNewItemSeen += OnNewItemSeen;
            //NPCs and Readables do not respond to all flags being reloaded, since they already resume their state from save file
            //StoryFlagManager.onStoryFlagsLoaded += OnTimePassing;
        }
        void OnDisable()
        {
            StoryFlagManager.onFlagAdded -= OnNewStoryFlag;
            StoryFlagManager.onTimePassing -= OnTimePassing;
            InventoryController.onNewItemSeen -= OnNewItemSeen;
            //StoryFlagManager.onStoryFlagsLoaded -= OnTimePassing;
        }
        //Changed to Start() from Awake() since it gave inconsistent behavior in terms of timing ~Lars
        // private void Start()
        // {
        //     //if not set, use the player's box
        //     if (thinkingBox == null) thinkingBox = Player.Instance.thinkingBox;

        //     _database = parser.ParseReadable(_sourceFile.text,
        //                             StoryFlagManager.Instance.flagDatabase.AsDictionary(),
        //                             dialogueReferences.GetItemDataMap(),
        //                             dialogueReferences.GetDialogueActionMap());
        //     //EvaluateActiveStage();

        //     //Player.Instance.thinkingBox.syllableCountCurve = syllableCountCurve;
        //     textCtxSource = new CancellationTokenSource();
        // }

        public void DisableInteractable()
        {
            if (_interactable != null)
            {
                isBeingDisabled = true;
                _interactable.SetInteractibility(false);
                HideStatusIndicator();
                isBeingDisabled = false;
                if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Interactable {_interactable.name} Disabled!");
            }
        }

        public void EnableInteractable()
        {
            if (_interactable != null)
            {
                _interactable.SetInteractibility(true);
                if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Interactable {_interactable.name} Enabled!");
            }
        }

        public void ShowStatusIndicator()
        {
            if(statusIndicator && statusIndicator.gameObject.activeSelf) statusIndicator.ShowTextbox(true);
        }

        public void SetStatusIndicatorText(bool isMainDialogue)
        {
            if(statusIndicator && statusIndicator.gameObject.activeSelf)
            {
                if (isMainDialogue)
                {
                    statusIndicator.SetTextColor(new Color(.75f, 0.1875f, 0.1875f));
                    statusIndicator.SetText("!");
                }
                else
                {
                    statusIndicator.SetTextColor(Color.white);
                    statusIndicator.SetText("...");
                }
            }
        }

        public void HideStatusIndicator() 
        {
            if(statusIndicator && statusIndicator.gameObject.activeSelf) statusIndicator.ShowTextbox(false);
        }

        private void OnDestroy()
        {
            CancelCurrentToken();
        }

        #region Stage Management

        private int GetActiveStageIndex() => _activeStage == null ? -1 : _database.storyStages.IndexOf(_activeStage);

        private void OnNewStoryFlag(StoryFlag flag)
        {
            if (_lastCompletedStageIndex == GetActiveStageIndex()) EvaluateActiveStage(flag.passesTime); //do this only if current stage is done
        }
        private void OnTimePassing()
        {
            if (_lastCompletedStageIndex == GetActiveStageIndex())  EvaluateActiveStage(true); //do this only if current stage is done
        }
        private void OnNewItemSeen(ItemData item)
        {
            if (_lastCompletedStageIndex == GetActiveStageIndex())  EvaluateActiveStage(); //do this only if current stage is done
        }

        public void OnDialogueFinished()
        {
            if (actionToTriggerAfterDialogue != null)
            {
                if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] invoking action {actionToTriggerAfterDialogue} after dialogue as planned");
                actionToTriggerAfterDialogue.Invoke();
                actionToTriggerAfterDialogue = null;
            }
            if (FlagToSetAfterDialogue != null)
            {
                if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Setting storyflag {FlagToSetAfterDialogue.id} after dialogue as planned");
                StoryFlagManager.Instance.AddFlag(FlagToSetAfterDialogue);
                FlagToSetAfterDialogue = null;
            }
            else if (_lastCompletedStageIndex == GetActiveStageIndex())  EvaluateActiveStage(); //do this only if current stage is done
        }
        private void EvaluateActiveStage(bool timePassed = false)
        {
            if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Re-evaluating active stage, current stage index is {GetActiveStageIndex()}");

            var flags = StoryFlagManager.Instance;
            var inventory = InventoryController.Instance;

            //this gets a default value if no target is found which will be null
            var next = _database.storyStages
                .Skip(_lastCompletedStageIndex + 1)
                .FirstOrDefault(s =>
                    flags.FlagListActive(s.RequiredFlags) &&
                    !flags.AnyFlagActive(s.RequiredAbsentFlags) &&
                    inventory.seenItems.IsSupersetOf(s.requiredItems) &&
                    !inventory.seenItems.Overlaps(s.requiredAbsentItems) &&
                    (!s.requiresTimePassing || timePassed));

            if (next == _activeStage || next == null)
            {
                if (_debugMode) Debug.Log($"[ReadableController: {character}] No new Active StoryStage detected");
                return; //if makes no difference nothing changes!
            }

            StartNewStoryStage(next);
        }

        private void StartNewStoryStage(ReadableStage stage)
        {
            //if the new stage has no locationDialogue, disable the readable before changing active stage
            var ld = stage.locationDialogue;
            if (ld == null || ld.StandardLines.Count == 0)
            {
                Debug.LogWarning($"[ReadableController: {transform.parent.gameObject.name}] Active StoryStage has no locationDialogue, Readable will be disabled!");
                // isEnabled = false;
                DisableInteractable();
            }


            //switch the stage
            _activeStage = stage;
            if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] New active StoryStage set with index {GetActiveStageIndex()}");
            if (_activeStage == null)
            {
                Debug.LogError($"[ReadableController: {transform.parent.gameObject.name}] No active StoryStage");
                return;
            }

            //update location indices
            _lineIndex = 0;

            //invoke any action that needs to be done immediately
            foreach (UnityEvent action in stage.stageActions)
            {
                action.Invoke();
            }
            

            //check if the new stage has a location assigned
            //It should just be a single one
            //(this is a double check, but readables as a whole are a mess secretly hehe)
            if (ld == null || ld.StandardLines.Count == 0)
            {
                _lastCompletedStageIndex = GetActiveStageIndex();
            }
            else
            {
                //re-enable if was disabled by previous empty stage, to allow for auto-re-enabling
                EnableInteractable();
                SetStatusIndicatorText(ld.isMainDialogue && showsExclamationMark); //shows the '!' or '...' indicator
                ShowStatusIndicator();
                if (!ld.isMainDialogue) 
                {
                    if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Active StoryStage {GetActiveStageIndex()} has no main dialogue to display, auto-completing!");
                    _lastCompletedStageIndex = GetActiveStageIndex();
                }
            }
        }

        /// <summary>
        /// Checks if the current active stage has a <main> LocationDialogue with 'normal' stages
        /// These are required for the StoryStage to be marked as 'completed' normally
        /// </summary>
        /// <returns></returns>
        private bool ActiveStageEmpty()
        {
            var ld = _activeStage.locationDialogue;

            if (ld == null) return true; //if no active stage, it can't be empty! (also prevents null ref errors)
            else if (ld.isMainDialogue && ld.StandardLines.Count > 0)
            {
                return false;
            }
            return true;
        }

        #endregion

        #region Story Stage API

        /// <summary>
        /// This function will only ever continue the active StoryStage, making it simpler
        /// </summary>
        /// <param name="location"></param>
        /// <returns></returns>
        public DialogueResult GetNextDialogue()
        {
            //Error handling
            if (_activeStage == null)
            {
                Debug.LogError($"[ReadableController: {transform.parent.gameObject.name}] No active StoryStage");
                return new DialogueResult(GetErrorLine());
            }
            var dialogue = _activeStage.locationDialogue;
            if (dialogue == null)
            {
                Debug.LogError($"[ReadableController: {transform.parent.gameObject.name}] Active StoryStage has no dialogue");
                return new DialogueResult(GetErrorLine());
            }

            //Repeat logic
            if (_lineIndex >= dialogue.StandardLines.Count)
            {
                if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Regular dialogue stages exhausted...");
                var repeatLine = dialogue.GetSpecialLine("repeat");
                if (repeatLine != null)
                {
                    if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] ...Displaying repeat stage");
                    return new DialogueResult(repeatLine, true);
                }
                else
                {
                    if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] ...But no repeat stage assigned, restarting _locationDialogue");
                    _lineIndex = 0;
                }
            }

            //regular line
            var res = new DialogueResult();
            res.Line = dialogue.StandardLines[_lineIndex];
            res.CloseAfter = res.Line.closeAfter; //when a stage is manually marked with it
            _lineIndex++;

            //check if _locDialogue is complete
            if (_lineIndex >= dialogue.StandardLines.Count)
            {
                if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Finished locationDialogue");
                res.CloseAfter = true;
                if (dialogue.isMainDialogue)
                {
                    if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Finished MAIN locationDialogue");
                    _lastCompletedStageIndex = GetActiveStageIndex();
                    SetStatusIndicatorText(false); //set indicator text to '...' (main dialogue is done)
                }
            }
            return res;
        }

        /// <summary>
        /// Returns null if no line in active StoryStage
        /// </summary>
        /// <param name="location"></param>
        /// <returns></returns>
        public DialogueLine GetLeaveRudeDialogue()
        {
            //Error handling
            if (_activeStage == null)
            {
                Debug.LogError($"[ReadableController: {transform.parent.gameObject.name}] No active StoryStage");
                return null;
            }
            var dialogue = _activeStage.locationDialogue;
            if (dialogue == null)
            {
                Debug.LogError($"[ReadableController: {transform.parent.gameObject.name}] Active StoryStage has no dialogue for location");
                return null;
            }
            return dialogue.GetSpecialLine("leave_rude"); //will be null if none found
        }
        public DialogueLine GetLeavePoliteDialogue()
        {
            //Error handling
            if (_activeStage == null)
            {
                Debug.LogError($"[ReadableController: {transform.parent.gameObject.name}] No active StoryStage");
                return null;
            }
            var dialogue = _activeStage.locationDialogue;
            if (dialogue == null)
            {
                Debug.LogError($"[ReadableController: {transform.parent.gameObject.name}] Active StoryStage has no dialogue for location");
                return null;
            }
            if (_lastCompletedStageIndex != GetActiveStageIndex())
            {
                if (_debugMode) Debug.Log($"[ReadableController]: Leave_polite dialogue requested for non-finished StoryStage, ignored!");
                return null;
            }
            return dialogue.GetSpecialLine("leave_polite"); //will be null anyway if none found
        }

        private DialogueLine GetErrorLine()
        {
            DialogueLine line = new DialogueLine();
            line.StageID = "repeat";
            line.Text = $"This text should not appear! Error!";
            return line;
        }

        #endregion

        #region Dialogue API

        [ContextMenu("Next Message")]
        public async void Next()
        {
            // if (!isEnabled) return;
            if (isTyping)
            {
                CancelCurrentToken();
                return;
            }


            if (isDialogueActive && MessageRead)
            {
                EndDialogue();
                OnDialogueFinished();
                return;
            }

            ResetToken();

            DialogueResult result = GetNextDialogue();
            MessageRead = result.CloseAfter;
            DialogueLine line = result.Line;

            if (line == null)
            {
                EndDialogue();
                return;
            }

            // Dialogue Actions
            foreach (UnityEvent action in line.dialogueActions)
            {
                action.Invoke();
            }

            // 5. Open Dialogue Box if it's currently closed
            if (!isDialogueActive)
            {
                thinkingBox.OpenDialogue();
                HideStatusIndicator();
                isDialogueActive = true;
            }

            try
            {
                isTyping = true;

                string[] messageLines = line.Text.Split('\n'); //Okay so I absolutely fucking hate this, this means speech HAS to be done by the dialogue box itself ~Lars
                thinkingBox.SetThinkingBoxOrientation(thinkingBoxFacesRight);
                currentTypingTask = thinkingBox.SetText(messageLines, character, textCtxSource.Token);

                await currentTypingTask;
            }
            catch (OperationCanceledException)
            {
                // Task cancelled
            }
            finally
            {
                isTyping = false;
            }
        }

        public void WalkAway()
        {
            if (isBeingDisabled) return; //when the StoryStage changes and this readable is no longer active, it will unfocus itself automatically. In this case prevent this function from running
            // if (!isEnabled) return;

            ResetToken();

            DialogueLine textToDisplay = null;

            //edge case: left on last dialogue box opened.
            //simply close the dialogue normally and evalutate the next stage.
            if (isDialogueActive && MessageRead)
            {
                Debug.LogWarning($"[ReadableController: {gameObject.name}]: Nice try playtester, but walkaway edge case triggered, ending dialogue normally!");
                EndDialogue();
                OnDialogueFinished();

                return;
            }

            if (isDialogueActive)
            {
                // Rude: Left while box was open
                textToDisplay = GetLeaveRudeDialogue();
            }
            else
            {
                // Polite: Left after closing the box
                // now only actually gets a message if the regular stages are done ~Lars
                textToDisplay = GetLeavePoliteDialogue();
            }

            if (textToDisplay != null)
            {
                foreach (UnityEvent action in textToDisplay.dialogueActions)
                {
                    action.Invoke();
                }
                _ = ShowShortMessage(textToDisplay.Text, character);
            }
            else
            {
                CancelCurrentToken();
                EndDialogue();
            }
        }

        private async Task ShowShortMessage(string message, DialogueSpeakerType character)
        {
            try
            {
                if (!isDialogueActive)
                {
                    thinkingBox.OpenDialogue();
                    isDialogueActive = true;
                }

                isTyping = true;
                thinkingBox.SetThinkingBoxOrientation(thinkingBoxFacesRight);
                await thinkingBox.SetText(message, character, textCtxSource.Token);
                isTyping = false;

                await Task.Delay((int)shortMessageDuration, textCtxSource.Token);
            }
            catch (OperationCanceledException) { }
            finally
            {
                EndDialogue();
            }
        }

        private void EndDialogue()
        {
            thinkingBox.CloseDialogue();
            isDialogueActive = false;
            isTyping = false;
            ShowStatusIndicator();

            CancelCurrentToken();
        }
        #endregion

        #region DialogueActionJargin

        //corner heads
        public void RevealNpcHead(int npc) => CornerHeadManager.Instance.RevealNpc((DialogueSpeakerType)npc); //Ah yes, more jank. Thanks Unity!

        public void UnlockMusicTheme(MusicTheme theme) => GameplayMusicManager.Instance.UnlockTheme(theme);
        public void QueueMusicTheme(MusicTheme theme) => GameplayMusicManager.Instance.QueuePriorityTheme(theme);


        //dangerous
        public void DisableStatusIndicator() 
        {
            if(statusIndicator && statusIndicator.gameObject.activeSelf) statusIndicator.gameObject.SetActive(false);
        }

        public void InvokeActionOnClose(string actionName)
        {
            if (actionToTriggerAfterDialogue != null) Debug.LogWarning($"[ReadableController: {transform.parent.gameObject.name}] there is already an action set to be triggered after dialogue, overwriting! Previous flag: {actionToTriggerAfterDialogue}, new action: {actionName}");
            if (dialogueReferences.GetDialogueActionMap().TryGetValue(actionName, out UnityEvent action)) //SUPER inefficient, we do not care
            {
                actionToTriggerAfterDialogue = action;
            }
            else
            {
                Debug.LogWarning($"[ReadableController: {transform.parent.gameObject.name}] Action {actionName} not found in DialogueReferences!");
            }
        }

        public void TryTakeItem(ItemTakeActionsArgs args)
        {
            if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Trying to take item {args.item} from player inventory");
            if (InventoryController.Instance.TryRemoveItemAtAny(args.item))
            {
                StoryFlagManager.Instance.AddFlag(args.OnSuccess);
                MessageRead = false; //IMPORTANT: this hack is what makes it seem like dialogue is continuous in our item taking instead of closing and re-opening
                HideStatusIndicator(); //what a hack, brilliant
            }
        }

        //Variant of TryTakeItem that does not keep the dialogue box open and only sets the success flag on dialogue closed
        //Used for readables that take an item but then are immediately disabled afterward
        //IMPORTANT: this does not actually take the item on close, but just sets the flag on close. Use regular InvokeActionOnClose for the former
        public void TryTakeItemOnClose(ItemTakeActionsArgs args)
        {
            if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Trying to take item {args.item} from player inventory");
            if (InventoryController.Instance.TryRemoveItemAtAny(args.item))
            {
                FlagToSetAfterDialogue = args.OnSuccess;
                //StoryFlagManager.Instance.AddFlag(args.OnSuccess);
                //MessageRead = false; //IMPORTANT: this hack is what makes it seem like dialogue is continuous in our item taking instead of closing and re-opening
            }
        }

        public void TryUseConsumableItem(ItemTakeActionsArgs args)
        {
            if(args.item.GetType() != typeof(ConsumableItem)) 
            {
                Debug.LogError($"[ReadableController: {transform.parent.gameObject.name}] Can't use item {args.item} because it is not a Consumable!");
                return;
            }
            var it = (ConsumableItem)args.item; //messy at best, I know
            if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Trying to use consumable item {args.item} from player inventory");
            if (it.TryUseOther())
            {
                StoryFlagManager.Instance.AddFlag(args.OnSuccess);
                MessageRead = false; //IMPORTANT: this hack is what makes it seem like dialogue is continuous in our item taking instead of closing and re-opening
                HideStatusIndicator(); //what a hack, brilliant
            }
        }

        public void TryGiveItem(ItemData item)
        {
            Debug.Log($"[ReadableController: {gameObject.name}] Trying to give item {item} from player inventory");
            
            //try to give the item directly to the inventory
            if (!item.TryWorldItemInteract())
            {
                //player inventory full, spawn on ground instead (at last interacted NpcLocation)
                Debug.Log($"[ReadableController: {gameObject.name}] Player inventory full, spawning item {item} with itemspawner.");
                GetComponent<SimpleItemSpawner>().SetAndSpawnItemLocal(item);
            }
        }

        public void GiveRecipe(RecipeItem item)
        {
            if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Trying to give recipe {item} to player recipe book");
            if (RecipeBookController.Instance.TryAddRecipe(item))
            {
                if (_debugMode) Debug.Log($"[ReadableController: {transform.parent.gameObject.name}] Successfully gave recipe {item} to player recipe book");
                //StoryFlagManager.Instance.AddFlag(args.OnSuccess);
                //MessageRead = false; //IMPORTANT: this hack is what makes it seem like dialogue is continuous in our item giving instead of closing and re-opening
            }
        }

        public void GiveStoryFlag(StoryFlag flag) => StoryFlagManager.Instance.AddFlag(flag); //required because StoryFlagManager is in a different scene

        public void GiveStoryFlagOnClose(StoryFlag flag)
        {
            if (FlagToSetAfterDialogue != null) Debug.LogWarning($"[ReadableController: {transform.parent.gameObject.name}] there is already a storyflag set to be given after dialogue, overwriting! Previous flag: {FlagToSetAfterDialogue.id}, new flag: {FlagToSetAfterDialogue.id}");
            FlagToSetAfterDialogue = flag;
        }

        public void DisableInteractableOnClose(Interactable interactable)
        {
            _interactable = interactable;
        }

        public void DisableInteractableOnStoryExhausted(Interactable interactable)
        {
            _interactable = interactable;
        }
        #endregion

        #region Cancellation Tokens
        private void CancelCurrentToken()
        {
            if (textCtxSource != null && !textCtxSource.IsCancellationRequested)
            {
                textCtxSource.Cancel();
                textCtxSource.Dispose();
            }
        }

        private void ResetToken()
        {
            CancelCurrentToken();
            textCtxSource = new CancellationTokenSource();
        }
        #endregion

        #region Save & Load

        [Header("Save Options")]
        [SerializeField] private string _guid;
        [ContextMenu("Generate GUID")]
        public void GenerateGuid()
        {
            _guid = Guid.NewGuid().ToString();
        }

        public void SaveData(ref WorldSaveData data)
        {
            data.NPCs.Add(new()
            {
                Guid = _guid,
                currentStageIndex = GetActiveStageIndex(),
                LastCompletedStageIndex = _lastCompletedStageIndex,
            });
        }

        public void LoadData(WorldSaveData data)
        {
            //this is stuff from Start() moved here due to race condition
            //if not set, use the player's box
            if (thinkingBox == null) thinkingBox = Player.Instance.thinkingBox;

            _database = parser.ParseReadable(_sourceFile.text,
                                    StoryFlagManager.Instance.flagDatabase.AsDictionary(),
                                    dialogueReferences.GetItemDataMap(),
                                    dialogueReferences.GetDialogueActionMap());

            textCtxSource = new CancellationTokenSource();


            foreach (NpcSaveData npcSaveData in data.NPCs)
            {
                if (npcSaveData.Guid == _guid)
                {
                    var currentStageIndex = npcSaveData.currentStageIndex;
                    if(_database.storyStages.Count <= currentStageIndex - 1 || currentStageIndex < 0)
                    {
                        Debug.LogError($"[ReadableController: {transform.parent.gameObject.name}] current stage index to load out of bounds:{currentStageIndex}. Check GUID clash. Restarting Readable");
                        EvaluateActiveStage(true);
                        return;
                    }
                    _lastCompletedStageIndex = npcSaveData.LastCompletedStageIndex;
                    StartNewStoryStage(_database.storyStages[npcSaveData.currentStageIndex]);
                    return;
                }
            }
            EvaluateActiveStage();
        }
        #endregion
    }

}