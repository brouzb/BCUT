#nullable disable
using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VideoCutter.Helpers
{
    public class MediaPlayerController
    {
        private readonly Panel _host;
        private MediaElement _player;
        private bool _pendingInitialPause;
        private double _volume = 1.0;
        private bool _isMuted = false;
        private double _speedRatio = 1.0;
        private int _rotationDegrees = 0;

        public event Action<double?> MediaOpened;
        public event Action<string> MediaFailed;

        public MediaPlayerController(Panel host)
        {
            _host = host;
        }

        public bool HasMedia => _player?.Source != null;

        public double PositionSeconds
        {
            get => _player != null ? _player.Position.TotalSeconds : 0;
            set
            {
                if (_player != null)
                    _player.Position = TimeSpan.FromSeconds(Math.Max(0, value));
            }
        }

        public double Volume
        {
            get => _volume;
            set
            {
                _volume = Math.Clamp(value, 0, 1);
                if (_player != null) _player.Volume = _volume;
            }
        }

        public bool IsMuted
        {
            get => _isMuted;
            set
            {
                _isMuted = value;
                if (_player != null && !_pendingInitialPause)
                    _player.IsMuted = _isMuted;
            }
        }

        public double SpeedRatio
        {
            get => _speedRatio;
            set
            {
                _speedRatio = value;
                if (_player != null) _player.SpeedRatio = _speedRatio;
            }
        }

        public int RotationDegrees
        {
            get => _rotationDegrees;
            set
            {
                _rotationDegrees = ((value % 360) + 360) % 360;
                if (_player != null)
                    _player.LayoutTransform = _rotationDegrees == 0 ? Transform.Identity : new RotateTransform(_rotationDegrees);
            }
        }

        public void Load(string filePath)
        {
            DisposeCurrent();
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;

            _rotationDegrees = 0;
            _speedRatio = 1.0;
            _pendingInitialPause = true;

            var me = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Manual,
                ScrubbingEnabled = true,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Volume = _volume,
                IsMuted = true, // Mute briefly during initial frame prime to avoid audio blip
                SpeedRatio = 1.0
            };

            me.MediaOpened += OnPlayerMediaOpened;
            me.MediaFailed += OnPlayerMediaFailed;

            _player = me;
            _host.Children.Add(me);

            me.Source = new Uri(Path.GetFullPath(filePath), UriKind.Absolute);
            me.Play();
        }

        private void OnPlayerMediaOpened(object sender, RoutedEventArgs e)
        {
            if (sender != _player) return;

            if (_pendingInitialPause)
            {
                _pendingInitialPause = false;
                _player.Pause();
                _player.Position = TimeSpan.Zero;
                _player.IsMuted = _isMuted;
                _player.Volume = _volume;
            }

            double? dur = _player.NaturalDuration.HasTimeSpan
                ? _player.NaturalDuration.TimeSpan.TotalSeconds
                : (double?)null;

            MediaOpened?.Invoke(dur);
        }

        private void OnPlayerMediaFailed(object sender, ExceptionRoutedEventArgs e)
        {
            if (sender != _player) return;
            _pendingInitialPause = false;
            _player.IsMuted = _isMuted;
            MediaFailed?.Invoke(e.ErrorException?.Message ?? "Unsupported codec");
        }

        public void Play()
        {
            if (_player == null) return;
            _pendingInitialPause = false;
            _player.IsMuted = _isMuted;
            _player.Volume = _volume;
            _player.Play();
            _player.SpeedRatio = _speedRatio;
        }

        public void Pause()
        {
            if (_player == null) return;
            _pendingInitialPause = false;
            _player.Pause();
            _player.IsMuted = _isMuted;
        }

        public void DisposeCurrent()
        {
            _pendingInitialPause = false;
            if (_player != null)
            {
                _player.MediaOpened -= OnPlayerMediaOpened;
                _player.MediaFailed -= OnPlayerMediaFailed;
                try { _player.Stop(); } catch { }
                try { _player.Close(); } catch { }
                try { _player.Source = null; } catch { }
                _player = null;
            }
            _host.Children.Clear();
        }
    }
}