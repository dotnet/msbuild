// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Text;
using System.Xml;
using Microsoft.Build.Construction;
using Microsoft.Build.Shared;

#nullable disable

namespace Microsoft.Build.Internal
{
    /// <summary>
    ///     Disposable helper class to wrap XmlReader / XmlTextReader functionality.
    /// </summary>
    internal class XmlReaderExtension : IDisposable
    {
#if RUNTIME_TYPE_NETCORE
        static XmlReaderExtension()
        {
            // Ensure that all Windows codepages are available once per process.
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
#endif

        /// <summary>
        ///     Creates an XmlReaderExtension with handle to an XmlReader.
        /// </summary>
        /// <param name="filePath">Path to the file on disk.</param>
        /// <param name="loadAsReadOnly">Whether to load the file in read-only mode.</param>
        /// <param name="setBaseUri">
        ///     Whether to populate <see cref="XmlReader.BaseURI"/> from <paramref name="filePath"/>.
        ///     Callers that already supply the path on <see cref="XmlDocumentWithLocation"/> and error locations can
        ///     pass <see langword="false"/> to skip <see cref="UriBuilder"/> allocation.
        /// </param>
        /// <returns>Disposable XmlReaderExtension object.</returns>
        internal static XmlReaderExtension Create(string filePath, bool loadAsReadOnly, bool setBaseUri = true)
        {
            return new XmlReaderExtension(filePath, loadAsReadOnly, setBaseUri);
        }

        private static readonly Encoding s_utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private readonly FileStream _stream;
        private readonly StreamReader _streamReader;

        private XmlReaderExtension(string file, bool loadAsReadOnly, bool setBaseUri)
        {
            try
            {
                // Note: Passing in UTF8 w/o BOM into StreamReader. If the BOM is detected StreamReader will set the
                // Encoding correctly (detectEncodingFromByteOrderMarks = true). The default is to use UTF8 (with BOM)
                // which will cause the BOM to be added when we re-save the file in cases where it was not present on
                // load.
                // StreamReader provides buffering (default 1024 keeps _maxCharsPerBuffer <= XmlTextReader's 4096-char
                // refill window so StreamReader decodes directly into XmlTextReader's buffer), so disable redundant
                // FileStream buffering to avoid double-buffering.
                // CodeQL [SM00414] False positive: XmlReaderExtension opens trusted project/props/targets XML files during evaluation.
#if NET
                const int fileStreamBufferSize = 0;
#else
                const int fileStreamBufferSize = 1;
#endif
                _stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, fileStreamBufferSize, FileOptions.SequentialScan);
                _streamReader = new StreamReader(_stream, s_utf8NoBom, detectEncodingFromByteOrderMarks: true);
                Encoding detectedEncoding;

                Reader = GetXmlReader(file, _streamReader, loadAsReadOnly, setBaseUri, out detectedEncoding);

                // Override detected encoding if an XML encoding attribute is specified and that encoding is sufficiently
                // different from the detected encoding.
                // Note: Using SimilarToEncoding to ensure that if the encoding is specified "utf-8" but the detected
                // encoding is UTF w/o BOM use the detected encoding and not utf-8 which will add a BOM on save.
                var encodingFromAttribute = GetEncodingFromAttribute(Reader);
                Encoding = encodingFromAttribute != null && !detectedEncoding.SimilarToEncoding(encodingFromAttribute)
                    ? encodingFromAttribute
                    : detectedEncoding;
            }
            catch
            {
                // GetXmlReader calls Read() to get Encoding and can throw. If it does, close
                // the streams as needed.
                Dispose();
                throw;
            }
        }

        internal XmlReader Reader { get; }

        internal Encoding Encoding { get; }

#if NET
        /// <summary>
        /// Gets the file's last-write time directly from the open file handle, avoiding a second path-based stat call.
        /// </summary>
        internal DateTime GetLastWriteTimeUtc() => File.GetLastWriteTimeUtc(_stream.SafeFileHandle);
#endif

        public void Dispose()
        {
            Reader?.Dispose();
            _streamReader?.Dispose();
            _stream?.Dispose();
        }

        private static XmlReader GetXmlReader(string file, StreamReader input, bool loadAsReadOnly, bool setBaseUri, out Encoding encoding)
        {
            // loadAsReadOnly is currently ignored.
            // Compatibility note: XmlReader.Create normalizes whitespace/newlines in ways that changed
            // observed project values (for example, multiline Exec commands and metadata), breaking
            // existing builds. We intentionally keep XmlTextReader behavior here to preserve those
            // established semantics until a non-reflection, compatibility-safe replacement exists.
            // Related history: #4210, #4213, #4083, #6232, #6669.
            // Share XmlDocumentWithLocation's lock-free XmlNameTable to avoid allocating a per-file NameTable
            // and re-atomizing element/attribute names during XmlDocument.Load.
            XmlNameTable sharedNameTable = XmlDocumentWithLocation.SharedNameTable;
            XmlReader reader = setBaseUri
                ? new XmlTextReader(new UriBuilder(Uri.UriSchemeFile, string.Empty) { Path = file }.ToString(), input, sharedNameTable) { DtdProcessing = DtdProcessing.Ignore }
                : new XmlTextReader(input, sharedNameTable) { DtdProcessing = DtdProcessing.Ignore };

            reader.Read();
            encoding = input.CurrentEncoding;

            return reader;
        }

        /// <summary>
        /// Get the Encoding type from the XML declaration tag
        /// </summary>
        /// <param name="reader">XML Reader object</param>
        /// <returns>Encoding if specified, else null.</returns>
        private static Encoding GetEncodingFromAttribute(XmlReader reader)
        {
            var encodingAttributeString = reader.GetAttribute("encoding");

            return !string.IsNullOrEmpty(encodingAttributeString)
                ? Encoding.GetEncoding(encodingAttributeString)
                : null;
        }
    }
}
