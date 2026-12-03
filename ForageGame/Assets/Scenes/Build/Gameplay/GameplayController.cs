using UnityEngine;
using Project.Menus;
using TDK.SaveSystem;
using System.Threading.Tasks;
using TDK.SceneSystem;
using Eflatun.SceneReference;
using TDK.PlayerSystem;
using TDK.ItemSystem.Types;
using TDK.ItemSystem.Inventory;
using AudioIntegration;
using UnityEngine.Events;
using TDK.CameraSystem;

public class GameplayController : MonoBehaviour
{
    public static GameplayController Instance { get; private set; }

    public enum State { Paused, Playing, Busy, Initial }
    public State _state { get; private set; } = State.Initial;
    [SerializeField] private TransitionScreenController _tsc;
    [SerializeField] private CameraController _cameraController;
    [SerializeField] public SaveManager _saveManager;
    [SerializeField] private CutoutController _cutoutController;
    [SerializeField] public UnityEvent onWakeUp; //for the bed to respond to it with an sfx

    [Header("Scenes")]
    [SerializeField] private SceneReference _worldScene;
    [SerializeField] private SceneReference _pauseScene;
    [SerializeField] private SceneReference _cutscene;

    [Header("First night cutscene stuff")]
    [SerializeField] private StoryFlag firstNight;
    [SerializeField] private RecipeItem sleepHint;
    [SerializeField] private MusicTheme firstNightTheme1;
    [SerializeField] private MusicTheme firstNightTheme2;

    void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }
        Instance = this;
    }

    // ------------ Transitions ------------

    public void QuitToDesktop()
    {
        SetGameState(State.Busy);
        SaveManager.Instance.SaveWorld();
        AppController.Instance.Quit();
    }

    public async Task QuitToMainMenu()
    {
        if (_state == State.Busy) return;
        SetGameState(State.Busy);
        await UnloadWorld();
        await AppController.Instance.ToMainMenu();
    }

    [SerializeField] private Canvas _hideItAll;

    public async Task FinishGame()
    {
        // if (_state == State.Busy) return;
        // SetGameState(State.Busy);
        // await UnloadWorld();

        _hideItAll.gameObject.SetActive(true);

        Debug.Log("[Gameplay] Unloading World.");
        RegionManager.Instance.DisableScanning();
        AudioManager.Instance.StopAndReleaseAll();
        // await _tsc.FadeOutAsync();
        await AwaitPadding();
        //StoryFlagManager.Instance.OnTimePassing(); //no, only when sleeping, not general unload
        SaveManager.Instance.SaveWorld();
        // await AwaitSaftey();
        await SceneServices.UnloadScene(_worldScene);
        await AwaitSaftey();
        Player.Instance.ResetAnimator();
        Debug.Log("[Gameplay] Unloaded World.");
        await AppController.Instance.ToCreditsSequence();
    }

    public async Task Sleep()
    {
        if (_state == State.Busy) return;
        SetGameState(State.Busy);
        Debug.Log("[Gameplay] Player sleeping.");

        Player.Instance.playerController.IsSleeping(true);

        // I hate my life fr chat
        Debug.Log("[Gameplay] Unloading World.");
        RegionManager.Instance.DisableScanning();
        AudioManager.Instance.StopAndReleaseAll();
        await _tsc.FadeOutAsync();
        await AwaitPadding();
        StoryFlagManager.Instance.OnTimePassing();

        bool isfirstNight = !StoryFlagManager.Instance.FlagActive(firstNight);
        StoryFlagManager.Instance.AddFlag(this.firstNight);// it does not matter if we keep adding the flag after the first night, nothing will change: this is here

        //TODO: just use await UnloadWorld()?
        SaveManager.Instance.SaveWorld();
        await SceneServices.UnloadScene(_worldScene);
        Player.Instance.ResetAnimator();
        Debug.Log("[Gameplay] Unloaded World.");

        if (isfirstNight) // first night cutscene
        {
            await AwaitSaftey();
            await SceneServices.LoadScene(_cutscene);
            //GameplayMusicManager.Instance.ForcePlayTheme(firstNightTheme1);
            await AwaitPadding();
            await ImageCutsceneController.Instance.PlayFirstNightSequence();
            //await AwaitPadding();
            await SceneServices.UnloadScene(_cutscene);
            //await AwaitSaftey();
        }

        Player.Instance.playerController.IsSleeping(false);
        await LoadWorld();
        Player.Instance.energy.TakeDamage(-9999);
        Player.Instance.energy.AddEnergy(9999);
        StoryFlagManager.Instance.OnTimePassing();
        SetGameState(State.Playing);

        //give the sleeping hint after first night
        if(isfirstNight) 
        {
            GameplayMusicManager.Instance.ForcePlayTheme(firstNightTheme2); //part 2, so will override part 1's reverb tail
            Player.Instance.playerThinkingHints.recipeToGiveOnClose = sleepHint; //so it gives it on hint close (do not throw in face, ruins the experience)
            // RecipeBookController.Instance.TryAddRecipe(sleepHint);
        }
        onWakeUp?.Invoke();
        Debug.Log("[Gameplay] Player slept.");

    }

    public async Task Death()
    {
        if (_state == State.Busy) return;
        SetGameState(State.Busy);
        Debug.Log("[Gameplay] Player dying.");


        Player.Instance._playerAnimator.IsDead(true);
        Player.Instance.playerController.WaterDeathCheck(); //ensures the 'waterwalking' doesn't happen when dying/respawning while swimming
        await Task.Delay(Mathf.CeilToInt(0.5f * 1000)); //animation (1 sec.) (cut at 0.5 sec.)

        await UnloadWorld();
        SwimCamZone.ResetCounter(); //reset the swim cam zone counter, so the camera doesn't stay zoomed out after death
        await LoadWorld();

        Player.Instance.energy.TakeDamage(-9999);
        Player.Instance.energy.AddEnergy(9999);
        StoryFlagManager.Instance.OnTimePassing(); //we'll count dying as 'sleeping' too, since that's where the player wakes up anyway
        SetGameState(State.Playing);
        onWakeUp?.Invoke(); //death also puts the player at the bed
        Debug.Log("[Gameplay] Player died.");
    }

    private bool _isCutsceneActive = false;

    public async Task InGameCutsceneStart(Animator cutsceneAnimator, string cutsceneName, bool lockInputs, bool pauseTime, bool useTransitionScreen)
    {
        if (_state == State.Busy) return;
        SetGameState(State.Busy);
        _isCutsceneActive = true;
        AppController.Instance.SetInputsActive(lockInputs);
        Time.timeScale = pauseTime ? 0 : 1;
        GameplayMusicManager.Instance.StopAndRelease(); //stop only the music, not the sfx / ambience
        if (useTransitionScreen)
        {
            await _tsc.FadeOutAsync();
            await AwaitPadding();
        }
        cutsceneAnimator.Play(cutsceneName);
        _cutoutController.UseCutout(false, true);
    }

    public async Task InGameCutsceneStop(bool useTransitionScreen, bool endGame = false)
    {
        if (!_isCutsceneActive) return;
        _isCutsceneActive = false;
        if (endGame)
        {
            await FinishGame();
            return;
        }
        SetGameState(State.Playing);
        if (useTransitionScreen)
        {
            await AwaitPadding();
            GameplayMusicManager.Instance.RestartScheduling();
            _tsc.FadeIn();
        }
    }

    public void Escape()
    {
        if (_state == State.Paused) PauseMenuController.Instance.Escape();
        else if (_state == State.Playing) _ = PauseGame();
    }

    public async Task PauseGame()
    {
        if (_state == State.Busy) return;
        AudioManager.Instance.OnGamePaused(); //timing is important, to not desync sfx
        SetGameState(State.Busy);
        Debug.Log("[Gameplay] Pausing game.");
        await SceneServices.LoadScene(_pauseScene);
        await AwaitSaftey();
        SetGameState(State.Paused);
        Debug.Log("[Gameplay] Paused game.");
    }

    public async Task ResumeGame()
    {
        if (_state == State.Busy) return;
        SetGameState(State.Busy);
        Debug.Log("[Gameplay] Resuming game.");
        await PauseMenuController.Instance.ExitAllMenus();
        await SceneServices.UnloadScene(_pauseScene);
        SetGameState(State.Playing);
        AudioManager.Instance.OnGameResumed();
        Debug.Log("[Gameplay] Resumed game.");
    }

    public async Task LoadWorld(string worldId = null)
    {
        if (_state == State.Busy) return;
        SetGameState(State.Busy);
        if (worldId != null) _saveManager.SelectWorld(worldId);
        await LoadWorld();
        SetGameState(State.Playing);
    }

    public async Task LoadDebug()
    {
        if (_state == State.Busy) return;
        SetGameState(State.Busy);
        _saveManager.SelectWorld("-1");
        await AwaitPadding();
        _tsc.FadeIn();
        SetGameState(State.Playing);
    }

    // PRIVATE TASKS

    private async Task LoadWorld() // PRIVATE == skip saftey check
    {
        Debug.Log("[Gameplay] Loading World.");
        await SceneServices.LoadScene(_worldScene);
        await AwaitSaftey();
        SaveManager.Instance.LoadWorld();
        await AwaitSaftey();
        await AwaitPadding();
        _cameraController.TeleportToTarget();
        _tsc.FadeIn();
        RegionManager.Instance.EnableScanning();
        GameplayMusicManager.Instance.RestartScheduling();
        Debug.Log("[Gameplay] Loaded World.");
    }

    private async Task UnloadWorld() // PRIVATE == skip saftey check
    {
        Debug.Log("[Gameplay] Unloading World.");
        RegionManager.Instance.DisableScanning();
        AudioManager.Instance.StopAndReleaseAll();
        await _tsc.FadeOutAsync();
        await AwaitPadding();
        //StoryFlagManager.Instance.OnTimePassing(); //no, only when sleeping, not general unload
        SaveManager.Instance.SaveWorld();
        await AwaitSaftey();
        await SceneServices.UnloadScene(_worldScene);
        await AwaitSaftey();
        Player.Instance.ResetAnimator();
        Debug.Log("[Gameplay] Unloaded World.");
    }

    // ------------ Other Functions ------------

    private async Task AwaitPadding()
    {
        await Task.Delay(Mathf.CeilToInt(500)); // time padding
        await AwaitSaftey();
    }

    private async Task AwaitSaftey()
    {
        await Task.Yield(); // Current Frame
        await Task.Yield(); // Awake Saftey
        await Task.Yield(); // Start Saftey
        await Task.Yield(); // Physics Saftey
        await Task.Yield(); // BONUS Saftey (you never know)
    }

    private void SetGameState(State gameState)
    {
        _state = gameState;

        switch (_state)
        {
            case State.Paused:
                Time.timeScale = 0f;
                AppController.Instance.SetInputsActive(true);
                Cursor.visible = true;
                break;
            case State.Playing:
                AppController.Instance.SetInputsActive(true);
                Time.timeScale = 1f;
                Cursor.visible = false;
                break;
            case State.Busy:
                AppController.Instance.SetInputsActive(false);
                Time.timeScale = 0f;
                Cursor.visible = false;
                break;
        }
    }
}