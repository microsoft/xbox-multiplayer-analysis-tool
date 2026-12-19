// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Linq;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture;

namespace XMAT.DesignSystem
{
    // The real review, as IncludeReviewWindow lays it out, with made-up paths: one file, a path with a character that
    // reverses the text after it, and the most that a review holds.
    public partial class IncludeReviewStory : Story
    {
        private const int MostFileNameChars = 20;

        public IncludeReviewStory()
        {
            InitializeComponent();
            OneFile.Child = Review(2, @"C:\data\lobby\join-body.json");
            HiddenCharacter.Child = Review(
                3, @"C:\data\avatar.png", "C:\\data\\invoice\u202egpj.exe", @"C:\data\join-body.json");
            Most.Child = Review(IncludeTemplate.MaxTokens, MostPaths());
        }

        private static ConfirmPanel Review(int tokens, params string[] paths) =>
            IncludeReviewWindow.CreatePanel(new IncludeReview(paths, tokens));

        // Sixteen paths as long as a path can be, each a folder and a file whose names are all characters that show as
        // their codes: the folder's word joiners, and each file's an invisible character of its own.
        private static string[] MostPaths()
        {
            const string Invisible =
                "\u200b\u200c\u200d\u200e\u200f\u202a\u202b\u202c\u202d\u202e\u2060\u2061\u2062\u2063\u2064\ufeff";
            string folder = @"C:\" + new string('\u2060', IncludeTemplate.MaxPathChars - 4 - MostFileNameChars);
            return Enumerable.Range(0, IncludeTemplate.MaxFiles)
                .Select(index => folder + @"\" + new string(Invisible[index], MostFileNameChars)).ToArray();
        }
    }
}
