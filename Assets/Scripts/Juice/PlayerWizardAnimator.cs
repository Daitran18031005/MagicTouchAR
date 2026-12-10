using MagicTouch.Gameplay;
using MagicTouch.Tracking;
using UnityEngine;

namespace MagicTouch.Juice
{
    /// <summary>
    /// Brings the player wizard to life: walks in, breathes, channels while a hand draws, casts on a hit, flinches when a
    /// life is lost, cheers on a boss kill. Frames are shown on a child "WizardBody"; the root keeps its original
    /// sprite (renderer off) because the boss code reads its bounds. Only the root's x moves, and only between boss fights.
    /// </summary>
    public sealed class PlayerWizardAnimator : MonoBehaviour
    {
        public const string ResourceName = "WizardAnimations";
        private const float WalkSpeed = 2.4f;      // world units per second
        private const float MaxStray = 1.5f;       // how far he follows the hand from his home spot
        private const float StartWalkAt = .55f;    // dead zone, so a shaky hand does not make him shuffle
        private const float StrokeGap = .35f;      // E and X need two strokes: keep the arms up between them
        private const float FootInset = .0625f;    // empty pixels under the shoes in Wizard.png

        private BossAnimationSet _set;
        private SpriteRenderer _root;
        private SpriteRenderer _body;
        private GameManager _game;
        private SoloBossEncounter _boss;
        private BossClip _clip;
        private int _frame;
        private float _frameTime;
        private bool _oneShot;
        private bool _walking;
        private float _drawHold;
        private int _castHand;
        private bool _castRight;
        private float _homeX;
        private int _score;
        private int _lives;

        /// <summary>Safe to call again; without the animation asset the wizard stays the plain static sprite.</summary>
        public static void Attach(GameManager game, SpriteRenderer wizard)
        {
            if (!Application.isPlaying || wizard == null || wizard.GetComponent<PlayerWizardAnimator>() != null) return;
            var set = Resources.Load<BossAnimationSet>(ResourceName);
            if (set == null || set.Get("idle") == null) return;
            wizard.gameObject.AddComponent<PlayerWizardAnimator>().Build(game, wizard, set);
        }

        private void Build(GameManager game, SpriteRenderer wizard, BossAnimationSet set)
        {
            _game = game;
            _root = wizard;
            _set = set;
            _homeX = transform.position.x;
            _score = game.score;
            _lives = game.lives;

            var body = new GameObject("WizardBody");
            body.transform.SetParent(transform, false);
            body.transform.localPosition = new Vector3(0f, wizard.sprite.bounds.min.y + FootInset, 0f);
            _body = body.AddComponent<SpriteRenderer>();
            _body.sharedMaterial = wizard.sharedMaterial;
            _body.sortingLayerID = wizard.sortingLayerID;
            _body.sortingOrder = wizard.sortingOrder;
            wizard.enabled = false;
            Play("idle", false);

            game.RoundStarted += WalkIn;
            game.OnScoreChanged += OnScore;
            game.OnLivesChanged += OnLives;
        }

        private void OnDestroy()
        {
            if (_game == null) return;
            _game.RoundStarted -= WalkIn;
            _game.OnScoreChanged -= OnScore;
            _game.OnLivesChanged -= OnLives;
        }

        private void WalkIn()
        {
            var cam = Camera.main;
            float left = cam != null ? cam.ViewportToWorldPoint(new Vector3(0f, .5f, Mathf.Abs(cam.transform.position.z))).x : -9f;
            SetX(left - 1f);
            _oneShot = false;
            _walking = true;
        }

        private void OnScore(int score)
        {
            if (score > _score) Cast(score - _score > 10); // more than one balloon scores above 10
            _score = score;
        }

        // A second hit while the first spell is still showing (two players, or a fast one) flows into the two-handed
        // cast instead of restarting the pose, which looked like a stutter.
        private void Cast(bool big)
        {
            _drawHold = 0f;
            bool casting = _oneShot && (_clip.key == "cast" || _clip.key == "cast_both");
            if (casting)
            {
                if (_clip.key == "cast_both" && _frame <= 2) return; // already at full power
                Play("cast_both", true, false, _clip.key == "cast_both" ? 2 : 1);
                return;
            }
            if (big)
            {
                Play("cast_both", true);
                return;
            }
            var bridge = HandTrackingBridge.Instance;
            float dx = bridge != null ? bridge.GetIndexTipWorldPosition(_castHand).x - transform.position.x : 0f;
            _castRight = Mathf.Abs(dx) < 1.2f ? !_castRight : dx > 0f; // drawn overhead: alternate the arms
            Play("cast", true, _castRight);
        }

        private void OnLives(int lives)
        {
            if (lives < _lives) Play("hurt", true);
            _lives = lives;
        }

        private void Update()
        {
            if (_game.currentState == GameState.Paused) return;
            float dt = Time.unscaledDeltaTime;
            if (!_oneShot) Choose(dt);
            Advance(dt);
        }

        private void Choose(float dt)
        {
            if (_boss == null) _boss = _game.GetComponent<SoloBossEncounter>();
            var phase = _boss != null && _boss.Progress != null && !_game.IsVersus ? _boss.Progress.Phase : SoloBossPhase.Minions;
            bool playing = _game.currentState == GameState.Playing;
            if (_game.SoloBossVictory || (playing && (phase == SoloBossPhase.Dying || phase == SoloBossPhase.Victory)))
            {
                Play("victory", false);
                return;
            }

            var bridge = HandTrackingBridge.Instance;
            bool pinching = playing && bridge != null && (bridge.IsPinching(0) || bridge.IsPinching(1));
            if (pinching) _castHand = bridge.IsPinching(0) ? 0 : 1;
            _drawHold = pinching ? StrokeGap : _drawHold - dt;
            bool drawing = _drawHold > 0f;
            float target = _homeX;
            if (playing && phase == SoloBossPhase.Minions && !_game.IsVersus && bridge != null)
            {
                int hand = bridge.IsHandDetected(0) ? 0 : bridge.IsHandDetected(1) ? 1 : -1;
                if (hand >= 0) target = HandX(bridge, hand);
            }

            float gap = target - transform.position.x;
            bool away = Mathf.Abs(transform.position.x - _homeX) > MaxStray + .1f; // still walking in from off screen
            _walking = Mathf.Abs(gap) > (_walking || target == _homeX ? .06f : StartWalkAt) && (away || !drawing);
            if (_walking)
            {
                SetX(Mathf.MoveTowards(transform.position.x, target, WalkSpeed * (away ? 2f : 1f) * dt));
                _body.flipX = gap < 0f;
                Play("walk", false);
                return;
            }
            _body.flipX = false;
            Play(drawing ? "channel" : "idle", false);
        }

        private float HandX(HandTrackingBridge bridge, int hand)
        {
            return _homeX + Mathf.Clamp(bridge.GetIndexTipWorldPosition(hand).x * .35f, -MaxStray, MaxStray);
        }

        private void SetX(float x)
        {
            var p = transform.position;
            p.x = x;
            transform.position = p;
        }

        private void Play(string key, bool oneShot, bool flip = false, int from = 0)
        {
            var clip = _set.Get(key);
            if (clip == null || clip.Length == 0) return;
            if (clip == _clip && !oneShot && _oneShot == oneShot) return;
            if (oneShot) _body.flipX = flip;
            _clip = clip;
            _oneShot = oneShot;
            _frame = from;
            _frameTime = 0f;
            _body.sprite = clip.frames[from];
        }

        private void Advance(float dt)
        {
            _frameTime += dt;
            while (_frameTime >= _clip.SecondsAt(_frame))
            {
                _frameTime -= _clip.SecondsAt(_frame);
                if (_frame + 1 < _clip.Length) _frame++;
                else if (!_oneShot) _frame = 0;
                else
                {
                    _oneShot = false; // the next Update picks the pose that fits
                    return;
                }
            }
            _body.sprite = _clip.frames[_frame];
            _body.color = _root.color;
        }
    }
}
