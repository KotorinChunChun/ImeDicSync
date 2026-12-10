namespace ImeSync;

internal static class GoogleApprovalChecks
{
    public static void RecordsApprovedVersion()
    {
        var directory = Directory.CreateTempSubdirectory("imesync-google-approval-");
        try
        {
            Require(GoogleWriteApproval.Read(directory.FullName) is null, "許可していない状態で版を返しました。");
            GoogleWriteApproval.Write(directory.FullName, "3.36.0.0");
            Require(GoogleWriteApproval.Read(directory.FullName) == "3.36.0.0", "許可した版を読み戻せません。");
            File.WriteAllText(Path.Combine(directory.FullName, GoogleWriteApproval.FileName), "{broken");
            Require(GoogleWriteApproval.Read(directory.FullName) is null, "壊れた記録を許可として扱いました。");

            Require(new GoogleToolState(true, "3.35.6350.0", Tested: true, Approved: false).WriteAllowed &&
                new GoogleToolState(true, "3.36.0.0", Tested: false, Approved: true).WriteAllowed &&
                !new GoogleToolState(true, "3.37.0.0", Tested: false, Approved: false).WriteAllowed &&
                !new GoogleToolState(false, null, false, false).WriteAllowed,
                "確認済み・許可済み・未許可の版の書き込み可否が正しくありません。");
            var report = GoogleDictionaryProvider.Diagnose(Path.Combine(directory.FullName, "missing.db"), directory.FullName);
            Require(report.GoogleApprovedVersion is null, "壊れた記録を診断に許可済みの版として出しました。");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
