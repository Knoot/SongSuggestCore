namespace ScoreSabersJson
{

    public class Metadata
    {
        public int total { get; set; } = -1; // A missing total cannot confirm an empty history.
        public int page { get; set; }
        public int itemsPerPage { get; set; }
    }

}
