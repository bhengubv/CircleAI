// CvFile.cs
//
// A CV, and the letter that goes with it, as files on this phone, and handed to the person.

using CircleAI.Documents;

namespace CircleAI.Assistant.Device;

/// <summary>Writes a CV and its letter where they can be sent from, and opens the phone's share sheet on them.</summary>
/// <remarks>
/// A REAL PDF, WHERE SOMETHING ELSE CAN OPEN IT. A CV is a document somebody SENDS - to an employer, to an agency, from
/// WhatsApp. The app's own folder on shared storage is removed with the app, and is readable by the share sheet without a
/// content provider.
/// </remarks>
internal static class CvFile
{
    /// <summary>Where they are. Settings lists what is here, and "Forget me" empties it.</summary>
    internal static string Folder =>
        global::Android.App.Application.Context.GetExternalFilesDir(null)?.AbsolutePath ?? AppPaths.Data;

    private const string Cv = "CV-", Letter = "Cover-Letter-";

    /// <summary>Whether a file in <see cref="Folder"/> is a CV.</summary>
    internal static bool IsCv(string name) => name.StartsWith(Cv, StringComparison.Ordinal) && name.EndsWith(".pdf", StringComparison.Ordinal);

    /// <summary>Whether a file in <see cref="Folder"/> is one of these: all of them are about the person, and "Forget me" takes them all.</summary>
    internal static bool IsOne(string name) => IsCv(name) || name.StartsWith(Letter, StringComparison.Ordinal) && name.EndsWith(".pdf", StringComparison.Ordinal);

    /// <summary>
    /// What a CV is called. <paramref name="job"/> is the advert it was aimed at, and keeps that CV from taking the place of
    /// the general one.
    /// </summary>
    internal static string NameOf(CvDocument cv, string? job = null) => Named(Cv, cv, job);

    /// <summary>What the letter that goes with it is called.</summary>
    internal static string LetterNameOf(CvDocument cv, string job) => Named(Letter, cv, job);

    private static string Named(string kind, CvDocument cv, string? job) =>
        kind + PdfSharpDocumentEngine.SafeFileStem(cv.FullName)
             + (string.IsNullOrWhiteSpace(job) ? "" : "-" + PdfSharpDocumentEngine.SafeFileStem(Career.ProfileTailoring.ShortTitle(job))) + ".pdf";

    /// <summary>Makes the PDF. Kept apart from <see cref="SendAsync"/> so that what was approved is what is sent.</summary>
    internal static async Task<byte[]> RenderAsync(CvDocument cv, CancellationToken ct) =>
        (await new PdfSharpDocumentEngine().RenderAsync(new DocumentRequest(DocumentKind.Cv, cv), ct).ConfigureAwait(false)).Bytes;

    /// <summary>Makes the letter's PDF.</summary>
    internal static async Task<byte[]> RenderAsync(CoverLetter letter, CancellationToken ct) =>
        (await new PdfSharpDocumentEngine().RenderAsync(new DocumentRequest(DocumentKind.CoverLetter, letter), ct).ConfigureAwait(false)).Bytes;

    /// <summary>Saves them and offers to send them, in one go; says what they are called and where to find them again.</summary>
    internal static async Task<string> SendAsync(string title, IReadOnlyList<(string Name, byte[] Pdf)> files, CancellationToken ct)
    {
        var shared = new List<Microsoft.Maui.ApplicationModel.DataTransfer.ShareFile>();
        foreach (var (name, pdf) in files)
        {
            var path = Path.Combine(Folder, name);
            await File.WriteAllBytesAsync(path, pdf, ct).ConfigureAwait(false);
            shared.Add(new Microsoft.Maui.ApplicationModel.DataTransfer.ShareFile(path));
        }

        // AND HANDED TO THE PERSON, TOGETHER. Saving without offering to send is half the job, and a letter sent apart from the
        // CV it is about is a letter nobody reads.
        try
        {
            await (shared.Count == 1
                ? Microsoft.Maui.ApplicationModel.DataTransfer.Share.RequestAsync(
                    new Microsoft.Maui.ApplicationModel.DataTransfer.ShareFileRequest { Title = title, File = shared[0] })
                : Microsoft.Maui.ApplicationModel.DataTransfer.Share.RequestAsync(
                    new Microsoft.Maui.ApplicationModel.DataTransfer.ShareMultipleFilesRequest { Title = title, Files = shared })).ConfigureAwait(false);
        }
        catch
        {
            // A phone with no app that takes a PDF still has the files. The sheet failing is not the save failing.
        }

        // NOT THE FOLDER'S PATH: it named one that no file manager on a phone of the last five years will open.
        return $"Saved as {string.Join(" and ", files.Select(f => f.Name))}. {(files.Count == 1 ? "It is" : "They are")} also under Settings, Documents.";
    }
}
