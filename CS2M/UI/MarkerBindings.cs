using System;
using System.Collections.Generic;
using Colossal.UI.Binding;
using CS2M.Systems;

namespace CS2M.UI
{
    public partial class UISystem
    {
        private ValueBinding<List<MapIndicator>> _mapIndicators;
        private Game.UISoundCollection _markerSounds;
        private long _saveMarkersAt;
        private event Action ResetMarkerBindings;

        private void RegisterMarkerBindings()
        {
            var s = Mod.Instance.Settings;
            AddBinding(_mapIndicators = new ValueBinding<List<MapIndicator>>(Mod.Name, "MapIndicators",
                new List<MapIndicator>(), new ListWriter<MapIndicator>(new ValueWriter<MapIndicator>())));

            static int Color(int choice) => choice >= 0 && choice <= 7 ? choice : 0;
            BindMarker(nameof(s.OwnMarkerColor), () => s.OwnMarkerColor, v => s.OwnMarkerColor = Color(v));
            BindMarker(nameof(s.OtherMarkerColor), () => s.OtherMarkerColor, v => s.OtherMarkerColor = Color(v));
            BindMarker(nameof(s.OwnMarkerSize), () => s.OwnMarkerSize, v => s.OwnMarkerSize = IndicatorMath.Size(v));
            BindMarker(nameof(s.OtherMarkerSize), () => s.OtherMarkerSize, v => s.OtherMarkerSize = IndicatorMath.Size(v));
            BindMarker(nameof(s.MarkerSound), () => s.MarkerSound, enabled =>
            {
                bool preview = enabled && !s.MarkerSound;
                s.MarkerSound = enabled;
                if (preview) PlayMarkerSound();
            });
            BindMarker(nameof(s.ShowMarkerArrows), () => s.ShowMarkerArrows, v => s.ShowMarkerArrows = v);
            BindMarker(nameof(s.CursorLabel), () => s.CursorLabel, v => s.CursorLabel = IndicatorMath.Clean(v));
            BindMarker(nameof(s.ShowCursorLabels), () => s.ShowCursorLabels, v => s.ShowCursorLabels = v);
            BindMarker(nameof(s.CursorLabelSize), () => s.CursorLabelSize, v => s.CursorLabelSize = IndicatorMath.Size(v, 75, 150));
            BindMarker(nameof(s.CursorLabelColor), () => s.CursorLabelColor, v => s.CursorLabelColor = Color(v));
            AddBinding(new TriggerBinding(Mod.Name, "ResetMarkers", () =>
            {
                s.ResetMarkers();
                ResetMarkerBindings?.Invoke();
                _saveMarkersAt = _panelClock.ElapsedMilliseconds + 500;
            }));
        }

        private void BindMarker<T>(string name, Func<T> get, Action<T> set)
        {
            set(get());
            var binding = new ValueBinding<T>(Mod.Name, name, get());
            AddBinding(binding);
            ResetMarkerBindings += () => binding.Update(get());
            AddBinding(new TriggerBinding<T>(Mod.Name, "Set" + name, value =>
            {
                set(value);
                binding.Update(get());
                _saveMarkersAt = _panelClock.ElapsedMilliseconds + 500;
            }));
        }

        private void SaveMarkerSettings()
        {
            if (_saveMarkersAt == 0) return;
            _saveMarkersAt = 0;
            try { Mod.Instance?.Settings?.ApplyAndSave(); }
            catch (Exception ex) { Log.Warn("[Markers] Could not save preferences: " + ex.Message); }
        }

        private void PlayMarkerSound()
        {
            if (_markerSounds == null)
                _markerSounds = UnityEngine.Resources.Load<Game.UISoundCollection>("Audio/UI Sounds");
            if (_markerSounds != null)
                _markerSounds.PlaySound("chirp-event", 1f);
        }

        private void TickMapIndicators()
        {
            long now = _panelClock.ElapsedMilliseconds;
            if (_saveMarkersAt != 0 && now >= _saveMarkersAt) SaveMarkerSettings();
            var items = _mapIndicators.value;
            bool clear = items.Count != 0;
            items.Clear();
            if (CanInspect)
            {
                var cursors = World.GetExistingSystemManaged<PlayerCursorSystem>();
                if (cursors != null)
                {
                    if (cursors.TakeMarkerCue()) PlayMarkerSound();
                    cursors.ProjectIndicators(items);
                }
            }
            if (clear || items.Count != 0) _mapIndicators.TriggerUpdate();
        }
    }

    internal readonly struct MapIndicator : IJsonWritable
    {
        private readonly int _id, _color;
        private readonly string _kind, _text;
        private readonly float _x, _y, _angle, _scale;

        internal MapIndicator(int id, string kind, float x, float y, float angle, int color, float scale, string text)
        {
            _id = id;
            _kind = kind;
            _x = x;
            _y = y;
            _angle = angle;
            _color = color;
            _scale = scale;
            _text = text;
        }

        public void Write(IJsonWriter writer)
        {
            writer.TypeBegin(typeof(MapIndicator).FullName);
            writer.PropertyName("id"); writer.Write(_id);
            writer.PropertyName("kind"); writer.Write(_kind);
            writer.PropertyName("x"); writer.Write(_x);
            writer.PropertyName("y"); writer.Write(_y);
            writer.PropertyName("angle"); writer.Write(_angle);
            writer.PropertyName("color"); writer.Write(_color);
            writer.PropertyName("scale"); writer.Write(_scale);
            writer.PropertyName("text"); writer.Write(_text);
            writer.TypeEnd();
        }
    }
}
