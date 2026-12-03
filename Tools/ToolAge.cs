namespace Rhodes.Core.Tools
{
    /// <summary>
    /// How long ago something was, in words ("3 days ago", "6 weeks ago"), so she can weigh how current a memory or
    /// a past chat is without doing date arithmetic.
    /// </summary>
    public static class ToolAge
    {
        public static string Describe(DateTimeOffset moment)
        {
            var age = DateTimeOffset.Now - moment;
            return age.TotalDays switch
            {
                < 1 => "today",
                < 2 => "yesterday",
                < 14 => $"{(int)age.TotalDays} days ago",
                < 60 => $"{(int)(age.TotalDays / 7)} weeks ago",
                < 730 => $"{(int)(age.TotalDays / 30)} months ago",
                _ => $"{(int)(age.TotalDays / 365)} years ago",
            };
        }
    }
}
