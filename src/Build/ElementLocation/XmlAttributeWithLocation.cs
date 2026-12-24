// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Threading;
using System.Xml;

#nullable disable

namespace Microsoft.Build.Construction
{
    /// <summary>
    /// Derivation of XmlAttribute to implement IXmlLineInfo
    /// </summary>
    internal class XmlAttributeWithLocation : XmlAttribute, IXmlLineInfo
    {
        private readonly int _line;
        private readonly int _column;

        /// <summary>
        /// Line, column, file information, materialized lazily on demand.
        /// </summary>
        private ElementLocation _elementLocation;

        /// <summary>
        /// Constructor without location information
        /// </summary>
        public XmlAttributeWithLocation(string prefix, string localName, string namespaceURI, XmlDocument document)
            : this(prefix, localName, namespaceURI, document, 0, 0)
        {
        }

        /// <summary>
        /// Constructor with location information
        /// </summary>
        public XmlAttributeWithLocation(string prefix, string localName, string namespaceURI, XmlDocument document, int lineNumber, int columnNumber)
            : base(prefix, localName, namespaceURI, document)
        {
            Assumed.PositiveOrZero(lineNumber, "Use zero for unknown");
            Assumed.PositiveOrZero(columnNumber, "Use zero for unknown");

            _line = lineNumber;
            _column = columnNumber;
        }

        /// <summary>
        /// Returns the line number if available, else 0.
        /// IXmlLineInfo member.
        /// </summary>
        public int LineNumber
        {
            [DebuggerStepThrough]
            get
            { return _line; }
        }

        /// <summary>
        /// Returns the column number if available, else 0.
        /// IXmlLineInfo member.
        /// </summary>
        public int LinePosition
        {
            [DebuggerStepThrough]
            get
            { return _column; }
        }

        /// <summary>
        /// Provides an ElementLocation for this attribute.
        /// </summary>
        /// <remarks>
        /// Should have at least the file name if the containing project has been given a file name,
        /// even if it wasn't loaded from disk, or has been edited since. That's because we set that
        /// path on our XmlDocumentWithLocation wrapper class.
        /// </remarks>
        internal ElementLocation Location
        {
            get
            {
                // Caching the element location object saves significant memory
                XmlDocumentWithLocation ownerDocumentWithLocation = (XmlDocumentWithLocation)OwnerDocument;
                string fullPath = ownerDocumentWithLocation.FullPath ?? String.Empty;
                ElementLocation location = Volatile.Read(ref _elementLocation);
                if (location is null || (!ReferenceEquals(location.File, fullPath) && !String.Equals(location.File, fullPath, StringComparison.OrdinalIgnoreCase)))
                {
                    ElementLocation created = ElementLocation.Create(fullPath, _line, _column);
                    if (location is null)
                    {
                        location = Interlocked.CompareExchange(ref _elementLocation, created, null) ?? created;
                    }
                    else
                    {
                        Volatile.Write(ref _elementLocation, created);
                        location = created;
                    }
                }

                return location;
            }
        }

        /// <summary>
        /// Whether location is available.
        /// IXmlLineInfo member.
        /// </summary>
        public bool HasLineInfo()
        {
            return _line != 0;
        }
    }
}
