// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Shouldly;
using Xunit;
using ProjectItemFactory = Microsoft.Build.Evaluation.ProjectItem.ProjectItemFactory;

#nullable disable

namespace Microsoft.Build.UnitTests.Definition
{
    /// <summary>
    /// Class containing tests for the ProjectItem and related functionality.
    /// </summary>
    public class ProjectItem_Tests
    {
        /// <summary>
        /// Make sure the CopyFrom actually does a clone.
        /// </summary>
        [Fact]
        public void CopyFromClonesMetadata()
        {
            ProjectItem item1 = GetOneItemFromFragment(@"<i Include='i1'><m>m1</m></i>");
            ProjectItemFactory factory = new ProjectItemFactory(item1.Project, item1.Xml);
            ProjectItem item2 = factory.CreateItem(item1, item1.Project.FullPath);

            item1.SetMetadataValue("m", "m2");
            item1.SetMetadataValue("n", "n1");

            Assert.Single(Helpers.MakeList(item2.Metadata));
            Assert.Equal(String.Empty, item2.GetMetadataValue("n"));
            Assert.Equal(1 + 15 /* built-in metadata */, item2.MetadataCount);

            // Should still point at the same XML items
            Assert.True(Object.ReferenceEquals(item1.DirectMetadata.First().Xml, item2.DirectMetadata.First().Xml));
        }

        [Fact]
        public void SmallDirectMetadataUsesArrayStorage()
        {
            ProjectItem item = GetOneItemFromFragment("<i Include='i1'><Link>l</Link><SubType>Code</SubType></i>");
            GetDirectMetadataStorage(item).ShouldBeOfType<ProjectMetadata[]>().Length.ShouldBe(2);
            item.RemoveMetadata("Link").ShouldBeTrue();
            item.RemoveMetadata("SubType").ShouldBeTrue();
            item.DirectMetadata.ShouldBeEmpty();
        }

        [Fact]
        public void DirectMetadataCaseInsensitiveOverwriteAndRemove()
        {
            ProjectItem item = GetOneItemFromFragment("<i Include='i1'><Link>a</Link><SubType>Code</SubType></i>");

            ProjectMetadata link = item.GetMetadata("Link");
            item.SetMetadataValue("LINK", "b").ShouldBeSameAs(link);
            item.DirectMetadataCount.ShouldBe(2);
            item.GetMetadataValue("link").ShouldBe("b");
            item.Xml.Metadata.Count.ShouldBe(2);

            item.RemoveMetadata("LINK").ShouldBeTrue();
            item.GetMetadata("Link").ShouldBeNull();
            item.HasMetadata("Link").ShouldBeFalse();
            item.RemoveMetadata("link").ShouldBeFalse();
            item.SetMetadataValue("Link", "c");
            item.DirectMetadata.Select(m => m.Name).ShouldBe(["SubType", "Link"], ignoreOrder: true);
            item.GetMetadataValue("LINK").ShouldBe("c");
        }

        [Fact]
        public void DirectMetadataViewIsLiveAndEnumeratesArraySnapshot()
        {
            ProjectItem item = GetOneItemFromFragment(CreateItemWithMetadata(2));
            ICollection<ProjectMetadata> view = item.DirectMetadata.ShouldBeAssignableTo<ICollection<ProjectMetadata>>();
            ProjectItem clone = new ProjectItemFactory(item.Project, item.Xml).CreateItem(item, item.Project.FullPath);
            view.Contains(clone.GetMetadata("m0")).ShouldBeTrue();

            using IEnumerator<ProjectMetadata> enumerator = view.GetEnumerator();
            item.SetMetadataValue("added", "x");
            item.RemoveMetadata("m1").ShouldBeTrue();
            view.Count.ShouldBe(2);
            view.Select(m => m.Name).ShouldBe(["m0", "added"]);

            enumerator.MoveNext().ShouldBeTrue();
            enumerator.Current.Name.ShouldBe("m0");
            enumerator.MoveNext().ShouldBeTrue();
            enumerator.Current.Name.ShouldBe("m1");
            enumerator.MoveNext().ShouldBeFalse();

            item.RemoveMetadata("m0").ShouldBeTrue();
            item.RemoveMetadata("added").ShouldBeTrue();
            view.ShouldBeEmpty();
            IEnumerable<ProjectMetadata> emptiedView = item.DirectMetadata;
            item.SetMetadataValue("new", "y");
            view.Single().Name.ShouldBe("new");
            emptiedView.Single().Name.ShouldBe("new");
        }

        [Fact]
        public void DirectMetadataViewFollowsPromotion()
        {
            ProjectItem item = GetOneItemFromFragment(CreateItemWithMetadata(8));
            ICollection<ProjectMetadata> view = item.DirectMetadata.ShouldBeAssignableTo<ICollection<ProjectMetadata>>();
            GetDirectMetadataStorage(item).ShouldBeOfType<ProjectMetadata[]>();

            item.SetMetadataValue("M8", "v8");
            GetDirectMetadataStorage(item).ShouldBeOfType<Collections.PropertyDictionary<ProjectMetadata>>();
            view.Count.ShouldBe(9);
            for (int i = 0; i < 9; i++)
            {
                item.GetMetadataValue($"M{i}").ShouldBe($"v{i}");
            }

            ProjectItem clone = new ProjectItemFactory(item.Project, item.Xml).CreateItem(item, item.Project.FullPath);
            view.Contains(clone.GetMetadata("m8")).ShouldBeTrue();
            item.RemoveMetadata("M8").ShouldBeTrue();
            item.GetMetadata("m8").ShouldBeNull();
            view.Count.ShouldBe(8);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(8)]
        [InlineData(9)]
        public void CreateItemFromSourceClonesDirectMetadata(int metadataCount)
        {
            ProjectItem source = GetOneItemFromFragment(CreateItemWithMetadata(metadataCount));
            ProjectItemFactory factory = new ProjectItemFactory(source.Project, source.Xml);

            ProjectItem clone = factory.CreateItem(source, source.Project.FullPath);

            clone.DirectMetadataCount.ShouldBe(metadataCount);
            foreach (ProjectMetadata original in source.DirectMetadata)
            {
                ProjectMetadata copy = clone.GetMetadata(original.Name);
                copy.ShouldNotBeSameAs(original);
                copy.Xml.ShouldBeSameAs(original.Xml);
                copy.EvaluatedValue.ShouldBe(original.EvaluatedValue);
            }

            source.SetMetadataValue("M0", "changed");
            clone.GetMetadataValue("m0").ShouldBe("v0");
        }

        [Theory]
        [InlineData(2)]
        [InlineData(8)]
        public async Task DirectMetadataConcurrentReadsDuringWrites(int metadataCount)
        {
            ProjectItem item = GetOneItemFromFragment(CreateItemWithMetadata(metadataCount));
            using CancellationTokenSource cancellation = new();
            TaskCompletionSource<bool> readCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task reader = Task.Run(() =>
            {
                try
                {
                    do
                    {
                        item.GetMetadataValue("M0").ShouldBe("v0");
                        item.HasMetadata("M1").ShouldBeTrue();
                        int count = 0;
                        foreach (ProjectMetadata metadatum in item.DirectMetadata)
                        {
                            metadatum.ShouldNotBeNull();
                            count++;
                        }

                        count.ShouldBeInRange(metadataCount, metadataCount + 1);
                        readCompleted.TrySetResult(true);
                    }
                    while (!cancellation.IsCancellationRequested);
                }
                catch (Exception ex)
                {
                    readCompleted.TrySetException(ex);
                    throw;
                }
            });

            try
            {
                await readCompleted.Task;
                for (int i = 0; i < 1000; i++)
                {
                    item.SetMetadataValue("Extra", "x");
                    item.RemoveMetadata("Extra").ShouldBeTrue();
                }
            }
            finally
            {
                cancellation.Cancel();
                await reader;
            }
        }

        private static object GetDirectMetadataStorage(ProjectItem item)
            => typeof(ProjectItem).GetField("_directMetadata", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(item);

        private static string CreateItemWithMetadata(int metadataCount)
            => "<i Include='i1'>" + string.Concat(Enumerable.Range(0, metadataCount).Select(i => $"<m{i}>v{i}</m{i}>")) + "</i>";

        /// <summary>
        /// Get items of item type "i" with using the item xml fragment passed in
        /// </summary>
        private static IList<ProjectItem> GetItemsFromFragment(string fragment)
        {
            string content = String.Format(
                ObjectModelHelpers.CleanupFileContents(@"
                    <Project xmlns='msbuildnamespace' ToolsVersion='msbuilddefaulttoolsversion'>
                        <ItemGroup>
                            {0}
                        </ItemGroup>
                    </Project>
                "),
                 fragment);

            IList<ProjectItem> items = GetItems(content);
            return items;
        }

        /// <summary>
        /// Get the item of type "i" using the item Xml fragment provided.
        /// If there is more than one, fail.
        /// </summary>
        private static ProjectItem GetOneItemFromFragment(string fragment)
        {
            IList<ProjectItem> items = GetItemsFromFragment(fragment);

            Assert.Single(items);
            return items[0];
        }

        /// <summary>
        /// Get the items of type "i" in the project provided
        /// </summary>
        private static IList<ProjectItem> GetItems(string content)
        {
            using ProjectRootElementFromString projectRootElementFromString = new(content);
            ProjectRootElement projectXml = projectRootElementFromString.Project;

            Project project = new Project(projectXml);
            IList<ProjectItem> item = Helpers.MakeList(project.GetItems("i"));

            return item;
        }
    }
}
