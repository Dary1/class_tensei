// class_tensei patch (REQ-0031) — not part of upstream MoonSharp. See TENSEI-PATCHES.md.
//
// table.sort used List<T>.Sort, i.e. the sort algorithm of whichever .NET runtime runs the script. The algorithm decides
// in which order equal elements end up and in which order a Lua comparator is called (instructions, side effects), so
// CoreCLR (server) and Mono (cabinet) could produce different tables from the same script. This is one fixed algorithm:
// the introspective sort that CoreCLR (.NET 8, System.Collections.Generic.ArraySortHelper<T> with a Comparison<T>; MIT
// licence, .NET Foundation) runs, so results on the server do not change. Verified against List<T>.Sort on .NET 8 by
// Tensei.Library.Tests (identical comparator calls and results for random inputs). An index running off the partition —
// only possible with an inconsistent order function — is Lua's error "invalid order function for sorting" (CoreCLR threw
// an ArgumentException that surfaced as an internal error).
using System;
using System.Collections.Generic;

namespace MoonSharp.Interpreter.Tensei
{
	public static class TenseiSort
	{
		private const int IntrosortSizeThreshold = 16;

		public static void Sort<T>(IList<T> keys, Comparison<T> comparer)
		{
			int n = keys.Count;
			if (n > 1) IntroSort(keys, 0, n, 2 * (Log2((uint)n) + 1), comparer);
		}

		private static int Log2(uint v)
		{
			int r = 0;
			while ((v >>= 1) != 0) r++;
			return r;
		}

		private static void IntroSort<T>(IList<T> keys, int lo, int size, int depthLimit, Comparison<T> comparer)
		{
			while (size > 1)
			{
				if (size <= IntrosortSizeThreshold)
				{
					if (size == 2) { SwapIfGreater(keys, comparer, lo, lo + 1); return; }
					if (size == 3)
					{
						SwapIfGreater(keys, comparer, lo, lo + 1);
						SwapIfGreater(keys, comparer, lo, lo + 2);
						SwapIfGreater(keys, comparer, lo + 1, lo + 2);
						return;
					}
					InsertionSort(keys, lo, size, comparer);
					return;
				}
				if (depthLimit == 0) { HeapSort(keys, lo, size, comparer); return; }
				depthLimit--;
				int p = PickPivotAndPartition(keys, lo, size, comparer);
				IntroSort(keys, lo + p + 1, size - (p + 1), depthLimit, comparer);
				size = p;
			}
		}

		private static void SwapIfGreater<T>(IList<T> keys, Comparison<T> comparer, int i, int j)
		{
			if (comparer(keys[i], keys[j]) > 0) { T k = keys[i]; keys[i] = keys[j]; keys[j] = k; }
		}

		private static void Swap<T>(IList<T> keys, int i, int j)
		{
			T k = keys[i]; keys[i] = keys[j]; keys[j] = k;
		}

		private static int PickPivotAndPartition<T>(IList<T> keys, int lo, int size, Comparison<T> comparer)
		{
			int hi = size - 1;
			int middle = hi >> 1;
			SwapIfGreater(keys, comparer, lo, lo + middle);
			SwapIfGreater(keys, comparer, lo, lo + hi);
			SwapIfGreater(keys, comparer, lo + middle, lo + hi);
			T pivot = keys[lo + middle];
			Swap(keys, lo + middle, lo + hi - 1);
			int left = 0, right = hi - 1;
			while (left < right)
			{
				while (true)
				{
					if (++left > hi) throw InvalidOrder();
					if (!(comparer(keys[lo + left], pivot) < 0)) break;
				}
				while (true)
				{
					if (--right < 0) throw InvalidOrder();
					if (!(comparer(pivot, keys[lo + right]) < 0)) break;
				}
				if (left >= right) break;
				Swap(keys, lo + left, lo + right);
			}
			if (left != hi - 1) Swap(keys, lo + left, lo + hi - 1);
			return left;
		}

		private static void HeapSort<T>(IList<T> keys, int lo, int n, Comparison<T> comparer)
		{
			for (int i = n >> 1; i >= 1; i--) DownHeap(keys, lo, i, n, comparer);
			for (int i = n; i > 1; i--)
			{
				Swap(keys, lo, lo + i - 1);
				DownHeap(keys, lo, 1, i - 1, comparer);
			}
		}

		private static void DownHeap<T>(IList<T> keys, int lo, int i, int n, Comparison<T> comparer)
		{
			T d = keys[lo + i - 1];
			while (i <= n >> 1)
			{
				int child = 2 * i;
				if (child < n && comparer(keys[lo + child - 1], keys[lo + child]) < 0) child++;
				if (!(comparer(d, keys[lo + child - 1]) < 0)) break;
				keys[lo + i - 1] = keys[lo + child - 1];
				i = child;
			}
			keys[lo + i - 1] = d;
		}

		private static void InsertionSort<T>(IList<T> keys, int lo, int size, Comparison<T> comparer)
		{
			for (int i = 0; i < size - 1; i++)
			{
				T t = keys[lo + i + 1];
				int j = i;
				while (j >= 0 && comparer(t, keys[lo + j]) < 0)
				{
					keys[lo + j + 1] = keys[lo + j];
					j--;
				}
				keys[lo + j + 1] = t;
			}
		}

		private static ScriptRuntimeException InvalidOrder() => new ScriptRuntimeException("invalid order function for sorting");
	}
}
