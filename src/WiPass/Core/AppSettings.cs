using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace WiPass.Core
{
    [DataContract]
    internal sealed class Place
    {
        [DataMember(Order = 1)] public string Id;
        [DataMember(Order = 2)] public string Name;
        /// <summary>DPAPI-encrypted, base64.</summary>
        [DataMember(Order = 3)] public string ProtectedPassword;
        /// <summary>Access point MAC addresses seen while connected at this place.</summary>
        [DataMember(Order = 4)] public List<string> Bssids;
        /// <summary>ISO 8601, UTC.</summary>
        [DataMember(Order = 5)] public string LastUsedUtc;

        public bool HasPassword { get { return !string.IsNullOrEmpty(ProtectedPassword); } }

        public Place Clone()
        {
            return new Place
            {
                Id = Id,
                Name = Name,
                ProtectedPassword = ProtectedPassword,
                Bssids = new List<string>(Bssids ?? new List<string>()),
                LastUsedUtc = LastUsedUtc
            };
        }
    }

    [DataContract]
    internal sealed class AppSettings
    {
        public const int MaxBssidsPerPlace = 300;

        [DataMember(Order = 1)] public int Version = 1;
        /// <summary>The shared network name (SSID) used at every place.</summary>
        [DataMember(Order = 2)] public string Ssid;
        [DataMember(Order = 3)] public List<Place> Places;
        [DataMember(Order = 4)] public string CurrentPlaceId;
        /// <summary>Profile XML copied from the user's own saved network, password removed.</summary>
        [DataMember(Order = 5)] public string ProfileTemplate;

        // Options are nullable so that settings files from older versions get the right defaults
        // (the JSON serializer does not run field initializers).
        [DataMember(Order = 6)] public bool? AutoSwitchOption;
        [DataMember(Order = 7)] public bool? StartWithWindowsOption;
        [DataMember(Order = 8)] public bool? AutoHotspotOption;

        /// <summary>Switch automatically when arriving at a place. Default: on.</summary>
        public bool AutoSwitch { get { return AutoSwitchOption ?? true; } set { AutoSwitchOption = value; } }
        /// <summary>Start WiPass when Windows starts. Default: on.</summary>
        public bool StartWithWindows { get { return StartWithWindowsOption ?? true; } set { StartWithWindowsOption = value; } }
        /// <summary>Turn on the laptop's mobile hotspot when connected. Default: off.</summary>
        public bool AutoHotspot { get { return AutoHotspotOption ?? false; } set { AutoHotspotOption = value; } }

        public bool IsConfigured
        {
            get { return !string.IsNullOrEmpty(Ssid) && Places != null && Places.Count > 0; }
        }

        public Place FindPlace(string id)
        {
            if (id == null || Places == null) return null;
            foreach (var p in Places) if (p.Id == id) return p;
            return null;
        }

        /// <summary>Place whose remembered access points include <paramref name="bssid"/>.</summary>
        public Place FindPlaceByBssid(string bssid)
        {
            if (bssid == null || Places == null) return null;
            foreach (var p in Places)
                if (p.Bssids != null && p.Bssids.Contains(bssid)) return p;
            return null;
        }

        /// <summary>
        /// How strongly the visible access points point at this place: an exact address match counts a lot,
        /// a "sibling" (same first 5 bytes — the same access point on another band or SSID slot) a little.
        /// </summary>
        public static int Score(Place p, ICollection<string> visibleBssids)
        {
            if (p.Bssids == null || visibleBssids == null || p.Bssids.Count == 0) return 0;
            int score = 0;
            var prefixes = new HashSet<string>();
            foreach (var b in p.Bssids) if (b.Length >= 14) prefixes.Add(b.Substring(0, 14));
            foreach (var v in visibleBssids)
            {
                if (p.Bssids.Contains(v)) score += 100;
                else if (v.Length >= 14 && prefixes.Contains(v.Substring(0, 14))) score += 10;
            }
            return score;
        }

        /// <summary>
        /// Places to try, best guess first: places that know the visible access points come first, then the
        /// most recently used. <paramref name="alreadyTriedId"/> is the place whose password Windows already has
        /// saved: when we are not connected, Windows has just tried that password and it did not work, so
        /// (unless the access points clearly say otherwise) that place goes last.
        /// Places without a password are left out.
        /// </summary>
        public List<Place> RankPlaces(ICollection<string> visibleBssids, string alreadyTriedId = null)
        {
            var ranked = new List<KeyValuePair<Place, int>>();
            foreach (var p in Places)
            {
                if (!p.HasPassword) continue;
                ranked.Add(new KeyValuePair<Place, int>(p, Score(p, visibleBssids)));
            }
            ranked.Sort((a, b) =>
            {
                int c = b.Value.CompareTo(a.Value);
                if (c != 0) return c;
                bool aTried = a.Key.Id == alreadyTriedId, bTried = b.Key.Id == alreadyTriedId;
                if (aTried != bTried) return aTried ? 1 : -1;
                return string.CompareOrdinal(b.Key.LastUsedUtc ?? "", a.Key.LastUsedUtc ?? "");
            });
            var result = new List<Place>();
            foreach (var kv in ranked) result.Add(kv.Key);
            return result;
        }

        /// <summary>
        /// While connected at a place: add newly seen access points of the school network that no other place
        /// has claimed (walking around a school reveals more of its access points).
        /// Returns true if something was added.
        /// </summary>
        public bool LearnUnclaimed(Place place, IEnumerable<string> bssids)
        {
            var add = new List<string>();
            foreach (var b in bssids)
            {
                if (string.IsNullOrEmpty(b) || add.Contains(b)) continue;
                if (place.Bssids != null && place.Bssids.Contains(b)) continue;
                bool claimed = false;
                foreach (var other in Places)
                    if (other != place && other.Bssids != null && other.Bssids.Contains(b)) { claimed = true; break; }
                if (!claimed) add.Add(b);
            }
            if (add.Count == 0) return false;
            Learn(place, add);
            return true;
        }

        /// <summary>Remember access points for a place; an access point belongs to one place only.</summary>
        public void Learn(Place place, IEnumerable<string> bssids)
        {
            var add = new List<string>();
            foreach (var b in bssids)
                if (!string.IsNullOrEmpty(b) && !add.Contains(b)) add.Add(b);
            if (add.Count == 0) return;
            foreach (var other in Places)
                if (other != place && other.Bssids != null)
                    other.Bssids.RemoveAll(add.Contains);
            if (place.Bssids == null) place.Bssids = new List<string>();
            foreach (var b in add)
                if (!place.Bssids.Contains(b)) place.Bssids.Add(b);
            if (place.Bssids.Count > MaxBssidsPerPlace)
                place.Bssids.RemoveRange(0, place.Bssids.Count - MaxBssidsPerPlace);
        }

        public AppSettings Clone()
        {
            var c = new AppSettings
            {
                Version = Version,
                Ssid = Ssid,
                CurrentPlaceId = CurrentPlaceId,
                ProfileTemplate = ProfileTemplate,
                AutoSwitchOption = AutoSwitchOption,
                StartWithWindowsOption = StartWithWindowsOption,
                AutoHotspotOption = AutoHotspotOption,
                Places = new List<Place>()
            };
            if (Places != null) foreach (var p in Places) c.Places.Add(p.Clone());
            return c;
        }

        private void Normalize()
        {
            if (Places == null) Places = new List<Place>();
            Places.RemoveAll(p => p == null);
            foreach (var p in Places)
            {
                if (string.IsNullOrEmpty(p.Id)) p.Id = Guid.NewGuid().ToString("N");
                if (p.Bssids == null) p.Bssids = new List<string>();
                if (p.Name == null) p.Name = "";
            }
        }

        public static AppSettings Load()
        {
            AppSettings s = null;
            try
            {
                if (File.Exists(AppPaths.SettingsFile))
                {
                    using (var fs = File.OpenRead(AppPaths.SettingsFile))
                        s = (AppSettings)new DataContractJsonSerializer(typeof(AppSettings)).ReadObject(fs);
                }
            }
            catch (Exception ex)
            {
                Log.Error("설정 파일을 읽지 못했습니다: " + ex.Message);
                try { File.Copy(AppPaths.SettingsFile, AppPaths.SettingsFile + ".broken", true); } catch { }
            }
            if (s == null) s = new AppSettings();
            s.Normalize();
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                string tmp = AppPaths.SettingsFile + ".tmp";
                using (var fs = File.Create(tmp))
                    new DataContractJsonSerializer(typeof(AppSettings)).WriteObject(fs, this);
                if (File.Exists(AppPaths.SettingsFile))
                    File.Replace(tmp, AppPaths.SettingsFile, null);
                else
                    File.Move(tmp, AppPaths.SettingsFile);
            }
            catch (Exception ex)
            {
                Log.Error("설정 저장 실패: " + ex.Message);
            }
        }
    }
}
