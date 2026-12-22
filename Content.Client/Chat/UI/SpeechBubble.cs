using Robust.Client.GameObjects;
using System.Linq;
using System.Numerics;
using Content.Client.Chat.Managers;
using Content.Shared._DeepLagoon.Speech;
using Content.Shared.CCVar;
using Content.Shared.Chat;
using Content.Shared.Speech;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.RichText;
using Robust.Shared.Configuration;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Client.Chat.UI
{
    public abstract partial class SpeechBubble : Control
    {
        [Dependency] private IGameTiming _timing = default!;
        [Dependency] private IEyeManager _eyeManager = default!;
        [Dependency] private IEntityManager _entityManager = default!;
        [Dependency] protected IConfigurationManager ConfigManager = default!;
        private readonly TransformSystem _transformSystem;

        public enum SpeechType : byte
        {
            Emote,
            Say,
            Whisper,
            Looc
        }

        /// <summary>
        ///     The total time a speech bubble stays on screen.
        /// </summary>
        private static readonly TimeSpan TotalTime = TimeSpan.FromSeconds(4);

        /// <summary>
        ///     The amount of time at the end of the bubble's life at which it starts fading.
        /// </summary>
        private static readonly TimeSpan FadeTime = TimeSpan.FromSeconds(0.25f);

        /// <summary>
        ///     The distance in world space to offset the speech bubble from the center of the entity.
        ///     i.e. greater -> higher above the mob's head.
        /// </summary>
        private const float EntityVerticalOffset = 0.5f;

        /// <summary>
        ///     The default maximum width for speech bubbles.
        /// </summary>
        public const float SpeechMaxWidth = 256;

        private readonly EntityUid _senderEntity;

        /// <summary>
        /// The time at which this bubble will die.
        /// </summary>
        private TimeSpan _deathTime;

        public float VerticalOffset { get; set; }
        private float _verticalOffsetAchieved;

        public Vector2 ContentSize { get; private set; }

        // man down
        public event Action<EntityUid, SpeechBubble>? OnDied;

        public static SpeechBubble CreateSpeechBubble(SpeechType type, ChatMessage message, EntityUid senderEntity, bool showSpeaker = true)
        {
            switch (type)
            {
                case SpeechType.Emote:
                    return new TextSpeechBubble(message, senderEntity, "emoteBox");

                case SpeechType.Say:
                    return new FancyTextSpeechBubble(message, senderEntity, "sayBox", showSpeaker: showSpeaker);

                case SpeechType.Whisper:
                    return new FancyTextSpeechBubble(message, senderEntity, "whisperBox", showSpeaker: showSpeaker);

                case SpeechType.Looc:
                    return new TextSpeechBubble(message, senderEntity, "emoteBox", Color.FromHex("#48d1cc"));

                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        public SpeechBubble(ChatMessage message, EntityUid senderEntity, string speechStyleClass, Color? fontColor = null, bool showSpeaker = true)
        {
            IoCManager.InjectDependencies(this);
            _senderEntity = senderEntity;
            _transformSystem = _entityManager.System<TransformSystem>();

            // Use text clipping so new messages don't overlap old ones being pushed up.
            RectClipContent = true;

            var style = _entityManager.TryGetComponent<SpeechComponent>(senderEntity, out var speech)
                ? speech.BubbleStyle : SpeechBubbleStyle.Default;
            var bubble = BuildBubble(message, speechStyleClass, fontColor, showSpeaker, style);

            AddChild(bubble);

            ForceRunStyleUpdate();

            bubble.Measure(Vector2Helpers.Infinity);
            ContentSize = bubble.DesiredSize;
            _verticalOffsetAchieved = -ContentSize.Y;
            _deathTime = _timing.RealTime + TotalTime;
        }

        protected abstract Control BuildBubble(ChatMessage message, string speechStyleClass, Color? fontColor, bool showSpeaker,
            SpeechBubbleStyle style);

        protected override void FrameUpdate(FrameEventArgs args)
        {
            base.FrameUpdate(args);

            var timeLeft = (float)(_deathTime - _timing.RealTime).TotalSeconds;
            if (_entityManager.Deleted(_senderEntity) || timeLeft <= 0)
            {
                // Timer spawn to prevent concurrent modification exception.
                Timer.Spawn(0, Die);
                return;
            }

            // Lerp to our new vertical offset if it's been modified.
            if (MathHelper.CloseToPercent(_verticalOffsetAchieved - VerticalOffset, 0, 0.1))
            {
                _verticalOffsetAchieved = VerticalOffset;
            }
            else
            {
                _verticalOffsetAchieved = MathHelper.Lerp(_verticalOffsetAchieved, VerticalOffset, 10 * args.DeltaSeconds);
            }

            if (!_entityManager.TryGetComponent<TransformComponent>(_senderEntity, out var xform) || xform.MapID != _eyeManager.CurrentMap)
            {
                Modulate = Color.White.WithAlpha(0);
                return;
            }

            if (timeLeft <= FadeTime.TotalSeconds)
            {
                // Update alpha if we're fading.
                Modulate = Color.White.WithAlpha(timeLeft / (float)FadeTime.TotalSeconds);
            }
            else
            {
                // Make opaque otherwise, because it might have been hidden before
                Modulate = Color.White;
            }

            var baseOffset = 0f;

            if (_entityManager.TryGetComponent<SpeechComponent>(_senderEntity, out var speech))
                baseOffset = speech.SpeechBubbleOffset;

            var offset = (-_eyeManager.CurrentEye.Rotation).ToWorldVec() * -(EntityVerticalOffset + baseOffset);
            var worldPos = _transformSystem.GetWorldPosition(xform) + offset;

            var lowerCenter = _eyeManager.WorldToScreen(worldPos) / UIScale;
            var screenPos = lowerCenter - new Vector2(ContentSize.X / 2, ContentSize.Y + _verticalOffsetAchieved);
            // Round to nearest 0.5
            screenPos = (screenPos * 2).Rounded() / 2;
            LayoutContainer.SetPosition(this, screenPos);

            var height = MathF.Ceiling(MathHelper.Clamp(lowerCenter.Y - screenPos.Y, 0, ContentSize.Y));
            SetHeight = height;
        }

        private void Die()
        {
            if (Disposed)
            {
                return;
            }

            OnDied?.Invoke(_senderEntity, this);
        }

        /// <summary>
        ///     Causes the speech bubble to start fading IMMEDIATELY.
        /// </summary>
        public void FadeNow()
        {
            if (_deathTime > _timing.RealTime)
            {
                _deathTime = _timing.RealTime + FadeTime;
            }
        }

        protected static FormattedMessage FormatSpeech(string message, Color? fontColor = null)
        {
            var msg = new FormattedMessage();
            if (fontColor != null)
                msg.PushColor(fontColor.Value);
            msg.AddMarkupOrThrow(message);
            return msg;
        }

        protected static FormattedMessage ExtractAndFormatSpeechSubstring(ChatMessage message, string tag, Color? fontColor = null)
        {
            return FormatSpeech(SharedChatSystem.GetStringInsideTag(message, tag), fontColor);
        }

    }

    public sealed class TextSpeechBubble : SpeechBubble
    {
        public TextSpeechBubble(ChatMessage message, EntityUid senderEntity, string speechStyleClass, Color? fontColor = null)
            : base(message, senderEntity, speechStyleClass, fontColor)
        {
        }

        protected override Control BuildBubble(ChatMessage message, string speechStyleClass, Color? fontColor, bool showSpeaker,
            SpeechBubbleStyle style)
        {
            var label = new RichTextLabel
            {
                MaxWidth = SpeechMaxWidth,
            };

            label.SetMessage(FormatSpeech(message.WrappedMessage, fontColor));

            var panel = new PanelContainer
            {
                StyleClasses = { "speechBox", speechStyleClass },
                Children = { label },
                ModulateSelfOverride = Color.White.WithAlpha(ConfigManager.GetCVar(CCVars.SpeechBubbleBackgroundOpacity))
            };

            return panel;
        }
    }

    public sealed class FancyTextSpeechBubble : SpeechBubble
    {

        public FancyTextSpeechBubble(ChatMessage message, EntityUid senderEntity, string speechStyleClass, Color? fontColor = null, bool showSpeaker = true)
            : base(message, senderEntity, speechStyleClass, fontColor, showSpeaker)
        {
        }

        protected override Control BuildBubble(ChatMessage message, string speechStyleClass, Color? fontColor, bool showSpeaker,
            SpeechBubbleStyle style) => BuildContent(message, speechStyleClass, fontColor, showSpeaker, style, ConfigManager);

        internal static Control BuildPreview(string name, string phrase, SpeechBubbleStyle style, bool whisper = false)
        {
            var speaker = FormattedMessage.EscapeText(name);
            var text = FormattedMessage.EscapeText(phrase);
            var message = new ChatMessage(whisper ? ChatChannel.Whisper : ChatChannel.Local, phrase,
                $"[BubbleHeader]{speaker}[/BubbleHeader] [BubbleContent]{text}[/BubbleContent]", NetEntity.Invalid, null);
            return BuildContent(message, whisper ? "whisperBox" : "sayBox", null, true, style,
                IoCManager.Resolve<IConfigurationManager>());
        }

        private const string RunicFont = "MinecraftEnchantment";
        private static readonly Type[] RunicTags = [typeof(ColorTag), typeof(FontTag)];

        private static void SetSpeechContent(RichTextLabel label, ChatMessage message, Color? fontColor)
        {
            var content = ExtractAndFormatSpeechSubstring(message, "BubbleContent", fontColor);
            if (!message.Message.Any(c => c is >= 'ᚠ' and <= 'ᛪ') ||
                !content.Any(node => node.Name == "font" && node.Value.StringValue == RunicFont))
            {
                label.SetMessage(content);
                return;
            }

            // Default bubble tags ignore fonts, and whisper italics replace the font.
            // Keep the speech color and supply only a fixed, client-selected font.
            var runic = new FormattedMessage();
            runic.PushTag(new MarkupNode("font", new MarkupParameter(RunicFont), null));
            foreach (var node in content)
            {
                if (node.IsPlainText)
                    runic.AddText(node.Value.StringValue ?? string.Empty);
                else if (node.Name == "color" && node.Closing)
                    runic.Pop();
                else if (node.Name == "color")
                    runic.PushTag(node);
            }
            runic.Pop();
            label.SetMessage(runic, RunicTags);
        }

        private static Control BuildContent(ChatMessage message, string speechStyleClass, Color? fontColor, bool showSpeaker,
            SpeechBubbleStyle style, IConfigurationManager configuration)
        {
            if (!configuration.GetCVar(CCVars.ChatEnableFancyBubbles))
            {
                var label = new RichTextLabel
                {
                    MaxWidth = SpeechMaxWidth
                };

                SetSpeechContent(label, message, fontColor);

                var unfanciedPanel = new PanelContainer
                {
                    StyleClasses = { "speechBox", speechStyleClass },
                    Children = { label },
                    ModulateSelfOverride = Color.White.WithAlpha(configuration.GetCVar(CCVars.SpeechBubbleBackgroundOpacity)),
                };
                ApplyStyle(unfanciedPanel, style);
                return unfanciedPanel;
            }

            var bubbleContent = new RichTextLabel
            {
                ModulateSelfOverride = Color.White.WithAlpha(configuration.GetCVar(CCVars.SpeechBubbleTextOpacity)),
                MaxWidth = SpeechMaxWidth,
                Margin = new Thickness(2, showSpeaker ? 6 : 2, 2, 2),
                StyleClasses = { "bubbleContent" },
            };

            //We'll be honest. *Yes* this is hacky. Doing this in a cleaner way would require a bottom-up refactor of how saycode handles sending chat messages. -Myr
            SetSpeechContent(bubbleContent, message, fontColor);

            //As for below: Some day this could probably be converted to xaml. But that is not today. -Myr
            var mainPanel = new PanelContainer
            {
                StyleClasses = { "speechBox", speechStyleClass },
                Children = { bubbleContent },
                ModulateSelfOverride = Color.White.WithAlpha(configuration.GetCVar(CCVars.SpeechBubbleBackgroundOpacity)),
                HorizontalAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Bottom,
                Margin = new Thickness(4, showSpeaker ? 14 : 2, 4, 2)
            };
            ApplyStyle(mainPanel, style);

            if (!showSpeaker)
                return mainPanel;

            var bubbleHeader = new RichTextLabel
            {
                ModulateSelfOverride = Color.White.WithAlpha(configuration.GetCVar(CCVars.SpeechBubbleSpeakerOpacity)),
                Margin = new Thickness(1, 1, 1, 1),
            };
            bubbleHeader.SetMessage(ExtractAndFormatSpeechSubstring(message, "BubbleHeader", fontColor));

            var headerPanel = new PanelContainer
            {
                StyleClasses = { "speechBox", speechStyleClass },
                Children = { bubbleHeader },
                ModulateSelfOverride = Color.White.WithAlpha(configuration.GetCVar(CCVars.ChatFancyNameBackground) ? configuration.GetCVar(CCVars.SpeechBubbleBackgroundOpacity) : 0f),
                HorizontalAlignment = HAlignment.Center,
                VerticalAlignment = VAlignment.Top
            };
            ApplyStyle(headerPanel, style);

            var panel = new PanelContainer
            {
                Children = { mainPanel, headerPanel }
            };

            return panel;
        }

        private static void ApplyStyle(PanelContainer panel, SpeechBubbleStyle style)
        {
            var (background, border) = style switch
            {
                SpeechBubbleStyle.Blue => ("#172d46", "#6da3d1"),
                SpeechBubbleStyle.Green => ("#153929", "#74b697"),
                SpeechBubbleStyle.Amber => ("#3b2817", "#cba265"),
                SpeechBubbleStyle.Violet => ("#322344", "#a891ce"),
                _ => (null, null),
            };
            if (background == null || border == null)
                return;

            var box = new StyleBoxFlat(Color.FromHex(background))
            {
                BorderColor = Color.FromHex(border),
                BorderThickness = new Thickness(1),
            };
            box.SetContentMarginOverride(StyleBox.Margin.Horizontal, 7);
            box.SetContentMarginOverride(StyleBox.Margin.Vertical, 2);
            panel.PanelOverride = box;
        }
    }
}
