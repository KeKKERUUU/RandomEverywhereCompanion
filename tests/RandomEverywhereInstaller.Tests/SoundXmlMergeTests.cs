using RandomEverywhereInstaller.Infrastructure.Companion;

namespace RandomEverywhereInstaller.Tests;

internal static partial class Program
{
    private static void SoundXmlMergePreservesExisting()
    {
        const string first = "<Sound WwiseEvent='custom_misc_sound_01' FileName='AND.first' LocalVar='CPLANDREW1'><VolumeCurve><Point Output='57'/></VolumeCurve></Sound>";
        const string second = "<Sound WwiseEvent='custom_misc_sound_01' FileName='AND.second' LocalVar='CPLANDREW2'><VolumeCurve><Point Output='35'/></VolumeCurve></Sound>";
        const string protectedEntry = "<!--ANDpax1DONOTCHANGETHEM--><Sound LocalVar='H145_PROTECTED' FileName='AND.pax1.t.on.top'/>";
        const string target = "<SoundInfo Version='0.1'>\r\n<SimVarSounds>" + protectedEntry + first + "<!-- fake </SimVarSounds> -->\r\n</SimVarSounds><Other keep='yes'/></SoundInfo>";
        var donor = "<SoundInfo><SimVarSounds>" + first.Replace("57", "35", StringComparison.Ordinal) + second + "</SimVarSounds></SoundInfo>";
        var result = SoundXmlEntryMerge.Merge(target, donor, ["ANDREW"]);
        Equal(1, result.Added);
        True(result.Xml.Contains(first, StringComparison.Ordinal), "Existing entry or volume was rewritten.");
        True(result.Xml.Contains(protectedEntry, StringComparison.Ordinal), "Protected section was rewritten.");
        var close = target.LastIndexOf("</SimVarSounds>", StringComparison.Ordinal);
        True(result.Xml.StartsWith(target[..close], StringComparison.Ordinal) && result.Xml.EndsWith(target[close..], StringComparison.Ordinal), "Existing XML bytes were changed around the insertion.");
        Equal(result.Xml, SoundXmlEntryMerge.Merge(result.Xml, donor, ["ANDREW"]).Xml);
        Equal(result.Xml, SoundXmlEntryMerge.Merge(result.Xml, donor, []).Xml);
        foreach (var newline in new[] { "\n", "\r" })
        {
            var alternate = target.Replace("\r\n", newline, StringComparison.Ordinal);
            var merged = SoundXmlEntryMerge.Merge(alternate, donor, ["ANDREW"]);
            Equal(1, merged.Added);
            True(merged.Xml.StartsWith(alternate[..alternate.LastIndexOf("</SimVarSounds>", StringComparison.Ordinal)], StringComparison.Ordinal), "Line ending handling changed existing XML.");
        }
        var missing = SoundXmlEntryMerge.Merge(target, donor, ["ANDREW", "DUSTIN"]);
        Equal(target, missing.Xml);
        Equal("DUSTIN", missing.MissingDonors.Single());
        var empty = SoundXmlEntryMerge.Merge("<SoundInfo><SimVarSounds hint='>' /></SoundInfo>", donor, ["ANDREW"]);
        Equal(2, empty.Added);
        True(empty.Xml.Contains("hint='>'", StringComparison.Ordinal), "Empty section attributes changed.");
        foreach (var invalid in new[]
        {
            "<!DOCTYPE SoundInfo [<!ENTITY x SYSTEM 'file:///secret'>]><SoundInfo><SimVarSounds>&x;</SimVarSounds></SoundInfo>",
            "<SoundInfo><SimVarSounds>" + second + second + "</SimVarSounds></SoundInfo>"
        })
        {
            var rejected = false;
            try { SoundXmlEntryMerge.Merge(target, invalid, ["ANDREW"]); }
            catch (Exception error) when (error is System.Xml.XmlException or InvalidDataException) { rejected = true; }
            True(rejected, "Unsafe or ambiguous donor accepted.");
        }
    }
}
