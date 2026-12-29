using System;
using System.IO;
using System.Windows.Forms;
using Xunit;
using readboard;

namespace Readboard.VerificationTests.Protocol
{
    public sealed class LegacySyncWindowLocatorTests
    {
        [Fact]
        public void Yike_lobby_title_matches()
        {
            Assert.True(LegacySyncWindowLocator.IsYikeTitleCandidate("弈客大厅"));
            Assert.True(LegacySyncWindowLocator.IsYikeTitleCandidate("弈客直播"));
            Assert.True(LegacySyncWindowLocator.IsYikeTitleCandidate("弈客直播 - 19路"));
            Assert.False(LegacySyncWindowLocator.IsYikeTitleCandidate("野狐"));
            Assert.False(LegacySyncWindowLocator.IsYikeTitleCandidate(string.Empty));
        }

        [Theory]
        [InlineData("弈客大廳")]
        [InlineData("Yike live")]
        [InlineData("Yike room")]
        [InlineData("Yike (弈客) ライブ (Shift+O)")]
        [InlineData("Yike (弈客) ルーム")]
        [InlineData("Yike 생중계")]
        [InlineData("Yike 실시간")]
        [InlineData("Yike 대국실")]
        [InlineData("Yike ไลฟ์")]
        [InlineData("เย้ ไลฟ์เลย")]
        [InlineData("ห้องยี้")]
        public void Yike_title_matches_in_every_host_language(string title)
        {
            Assert.True(LegacySyncWindowLocator.IsYikeTitleCandidate(title));
            Assert.True(LegacySyncWindowLocator.IsYikeTitleCandidate(title + "  —  186031"));
        }

        [Theory]
        [InlineData("Yike Live Center")]
        [InlineData("Open Yike web page")]
        [InlineData("Yike")]
        public void Other_yike_titles_do_not_match(string title)
        {
            Assert.False(LegacySyncWindowLocator.IsYikeTitleCandidate(title));
        }

        [Theory]
        [InlineData("弈客大厅")]
        [InlineData("Yike 대국실")]
        [InlineData("ห้องยี้")]
        public void Window_title_is_read_independently_of_the_system_code_page(string title)
        {
            NativeWindow window = new NativeWindow();
            window.CreateHandle(new CreateParams { Caption = title });
            try
            {
                Assert.Equal(title, LegacySyncWindowLocator.GetWindowTitle(window.Handle));
            }
            finally
            {
                window.DestroyHandle();
            }
        }

        [Fact]
        public void AppendMatchesForProcess_DisposesProcessWithinProbeScope()
        {
            string source = LoadSource("readboard", "Core", "Protocol", "LegacySyncWindowLocator.cs");
            string methodSlice = GetMethodSlice(source, "private static void AppendMatchesForProcess(");

            Assert.Contains("using (Process process = Process.GetProcessById(processId))", methodSlice);
            Assert.Contains("if (!process.ProcessName.Contains(processName))", methodSlice);
        }

        private static string LoadSource(params string[] segments)
        {
            string path = Path.Combine(VerificationFixtureLocator.RepositoryRoot(), Path.Combine(segments));
            return File.ReadAllText(path);
        }

        private static int IndexOfRequired(string source, string value)
        {
            int index = source.IndexOf(value, StringComparison.Ordinal);
            Assert.True(index >= 0, "Expected to find source fragment: " + value);
            return index;
        }

        private static string GetMethodSlice(string source, string methodSignature)
        {
            int startIndex = IndexOfRequired(source, methodSignature);
            int nextMethodIndex = source.IndexOf("\n        private ", startIndex + methodSignature.Length, StringComparison.Ordinal);
            int publicMethodIndex = source.IndexOf("\n        public ", startIndex + methodSignature.Length, StringComparison.Ordinal);
            int internalMethodIndex = source.IndexOf("\n        internal ", startIndex + methodSignature.Length, StringComparison.Ordinal);
            if (publicMethodIndex >= 0 && (nextMethodIndex < 0 || publicMethodIndex < nextMethodIndex))
                nextMethodIndex = publicMethodIndex;
            if (internalMethodIndex >= 0 && (nextMethodIndex < 0 || internalMethodIndex < nextMethodIndex))
                nextMethodIndex = internalMethodIndex;
            if (nextMethodIndex < 0)
                nextMethodIndex = source.Length;
            return source.Substring(startIndex, nextMethodIndex - startIndex);
        }
    }
}
