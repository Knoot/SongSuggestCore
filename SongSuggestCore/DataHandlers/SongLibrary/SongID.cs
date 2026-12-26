namespace SongLibraryNS
{
    public abstract class SongID
    {
        // Abstract property to represent the prefix
        abstract public string Prefix { get; }
        public string Value;
        public string UniqueID => $"{Prefix}{Value}".ToUpperInvariant();

        protected Song _cachedSong;
        private SongLibraryInstance cachedLibrary;

        protected SongID() { }

        public Song GetSong()
        {
            var library = SongLibrary.Active;
            if (_cachedSong == null || !ReferenceEquals(library, cachedLibrary))
            {
                _cachedSong = library.SongIDToSong(this);
                cachedLibrary = library;
            }
            return _cachedSong;
        }

        //For the Song Library to set the primary song in the _cachedSong
        internal void SetSong(Song song)
        {
            _cachedSong = song;
            cachedLibrary = SongLibrary.Active;
        }

        public SongID(string value)
        {
            Value = value;
        }

        public static implicit operator string(SongID id) => id.Value;

        //Allow comparison between songID objects. Goal is to return if 2 SongID's would produce same underlying Song.
        //Dual Nulls are handled as normal C# code
        public override bool Equals(object obj)
        { 
            if (!(obj is SongID songID)) return false;
            var left = GetSong();
            var right = songID.GetSong();
            return left == null || right == null ? UniqueID == songID.UniqueID : left.internalID == right.internalID;
        }

        public static bool operator ==(SongID left, SongID right)
        {
            return Equals(left, right);
        }
        public static bool operator !=(SongID left, SongID right)
        {
            return !Equals(left, right);
        }

        public override int GetHashCode()
        {
            // Preserve local/session dictionary keys across a ranked catalog swap.
            return (GetSong()?.internalID ?? UniqueID).GetHashCode();
        }
    }

    //ID in the internal format (Generated automatic from a Song object based on Hash, Difficulty, Characteristic)
    //Offers a Static get UID as well for SongLibrary
    public class InternalID : SongID
    {
        public override string Prefix => "ID";                                                              //Unique Prefix for the ID
        //public static implicit operator InternalID(string value) => new InternalID { Value = value };       //Creation from String
        public static implicit operator InternalID(string value) => (InternalID)SongLibrary.StringIDToSongID(value, SongIDType.Internal);       //Creation from String

        //For Song Library to get the UID string for a given song.
        internal static string GetUID(string ID)
        {
            return $"ID{ID}".ToUpperInvariant();
        }
    }

    //BeatLeader SongID
    public class BeatLeaderID : SongID
    {
        public override string Prefix => "BL";
        //public static implicit operator BeatLeaderID(string value) => new BeatLeaderID { Value = value };
        public static implicit operator BeatLeaderID(string value) => (BeatLeaderID)SongLibrary.StringIDToSongID(value, SongIDType.BeatLeader);       //Creation from String
    }

    //ScoreSaber SongID
    public class ScoreSaberID : SongID
    {
        public override string Prefix => "SS";
        //public static implicit operator ScoreSaberID(string value) => new ScoreSaberID { Value = value };
        public static implicit operator ScoreSaberID(string value) => (ScoreSaberID)SongLibrary.StringIDToSongID(value, SongIDType.ScoreSaber);       //Creation from String
    }
}