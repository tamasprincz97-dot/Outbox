# Saved local comparison measurements

Generated from raw sample JSON by `benchmarks/Outbox.Comparisons/summarize-results.ps1`. Every B/op value is per transaction/batch. Five sample medians and sample throughput ranges are shown; these are local observations, not confidence bounds. See the main review for exact boundaries and limitations.

## baseline-v1

Raw evidence: [samples](../../benchmarks/Outbox.Comparisons/results/baseline-v1/samples.json), [environment/correctness](../../benchmarks/Outbox.Comparisons/results/baseline-v1/environment.json).

| Library | JSON bytes | Batch | msg/s median | sample min-max msg/s | p95 ms median | allocated B/op median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| EricksonLopez | 512 | 1 | 571 | 516-613 | 2.029 | 6,957 |
| MassTransit | 512 | 1 | 310 | 283-318 | 3.654 | 121,104 |
| Princz | 512 | 1 | 641 | 537-648 | 1.736 | 4,414 |
| SlimMessageBus | 512 | 1 | 583 | 542-631 | 1.835 | 9,462 |
| Wolverine | 512 | 1 | 608 | 519-623 | 1.830 | 11,219 |
| EricksonLopez | 512 | 100 | 21,897 | 20,614-24,648 | 5.144 | 93,516 |
| MassTransit | 512 | 100 | 8,470 | 7,626-9,046 | 14.747 | 3,617,085 |
| Princz | 512 | 100 | 24,173 | 23,800-26,443 | 4.908 | 137,150 |
| SlimMessageBus | 512 | 100 | 2,280 | 2,175-2,363 | 46.584 | 578,975 |
| Wolverine | 512 | 100 | 29,257 | 25,916-29,842 | 4.275 | 748,269 |
| EricksonLopez | 8192 | 1 | 576 | 558-583 | 1.942 | 14,066 |
| MassTransit | 8192 | 1 | 350 | 324-367 | 3.127 | 130,021 |
| Princz | 8192 | 1 | 587 | 577-605 | 1.877 | 3,749 |
| SlimMessageBus | 8192 | 1 | 583 | 560-595 | 1.873 | 16,381 |
| Wolverine | 8192 | 1 | 569 | 495-593 | 1.908 | 33,459 |
| EricksonLopez | 8192 | 100 | 5,578 | 3,366-5,809 | 21.732 | 861,642 |
| MassTransit | 8192 | 100 | 3,749 | 1,953-3,859 | 39.483 | 5,163,978 |
| Princz | 8192 | 100 | 9,419 | 5,164-10,230 | 14.245 | 137,114 |
| SlimMessageBus | 8192 | 100 | 1,609 | 1,238-1,684 | 74.073 | 1,346,994 |
| Wolverine | 8192 | 100 | 6,792 | 3,044-7,552 | 24.774 | 3,052,408 |

## pooled-v2

Raw evidence: [samples](../../benchmarks/Outbox.Comparisons/results/pooled-v2/samples.json), [environment/correctness](../../benchmarks/Outbox.Comparisons/results/pooled-v2/environment.json).

| Library | JSON bytes | Batch | msg/s median | sample min-max msg/s | p95 ms median | allocated B/op median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Princz | 512 | 1 | 624 | 607-637 | 1.819 | 4,587 |
| PrinczV2 | 512 | 1 | 623 | 617-630 | 1.738 | 3,363 |
| Princz | 512 | 100 | 24,762 | 23,373-26,850 | 4.688 | 137,954 |
| PrinczV2 | 512 | 100 | 21,587 | 20,367-22,099 | 5.123 | 75,479 |
| Princz | 8192 | 1 | 623 | 584-651 | 1.793 | 3,949 |
| PrinczV2 | 8192 | 1 | 616 | 579-636 | 1.936 | 2,755 |
| Princz | 8192 | 100 | 11,198 | 10,779-11,666 | 11.231 | 137,328 |
| PrinczV2 | 8192 | 100 | 10,091 | 9,702-10,365 | 11.720 | 74,916 |

## array-candidate

Raw evidence: [samples](../../benchmarks/Outbox.Comparisons/results/array-candidate/samples.json), [environment/correctness](../../benchmarks/Outbox.Comparisons/results/array-candidate/environment.json).

| Library | JSON bytes | Batch | msg/s median | sample min-max msg/s | p95 ms median | allocated B/op median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Princz | 512 | 1 | 589 | 552-677 | 1.876 | 4,591 |
| PrinczArray | 512 | 1 | 611 | 423-620 | 1.760 | 3,133 |
| PrinczV2 | 512 | 1 | 575 | 471-644 | 1.965 | 3,377 |
| Princz | 512 | 100 | 23,018 | 21,487-26,846 | 5.192 | 137,647 |
| PrinczArray | 512 | 100 | 22,084 | 21,169-26,560 | 4.916 | 16,577 |
| PrinczV2 | 512 | 100 | 19,944 | 17,553-22,639 | 6.390 | 75,831 |
| Princz | 8192 | 1 | 586 | 572-617 | 1.939 | 3,949 |
| PrinczArray | 8192 | 1 | 555 | 521-622 | 1.963 | 2,570 |
| PrinczV2 | 8192 | 1 | 576 | 549-647 | 1.933 | 2,773 |
| Princz | 8192 | 100 | 11,167 | 10,650-11,540 | 10.698 | 137,314 |
| PrinczArray | 8192 | 100 | 7,961 | 6,552-8,420 | 14.215 | 15,988 |
| PrinczV2 | 8192 | 100 | 10,029 | 9,976-10,716 | 11.560 | 74,902 |

## commandpool-candidate

Raw evidence: [samples](../../benchmarks/Outbox.Comparisons/results/commandpool-candidate/samples.json), [environment/correctness](../../benchmarks/Outbox.Comparisons/results/commandpool-candidate/environment.json).

| Library | JSON bytes | Batch | msg/s median | sample min-max msg/s | p95 ms median | allocated B/op median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| CommandPool | 512 | 1 | 627 | 581-651 | 1.783 | 2,310 |
| Princz | 512 | 1 | 666 | 644-678 | 1.728 | 4,591 |
| PrinczArray | 512 | 1 | 615 | 575-626 | 1.812 | 3,127 |
| CommandPool | 512 | 100 | 25,620 | 22,516-27,774 | 4.388 | 15,697 |
| Princz | 512 | 100 | 24,928 | 21,422-25,968 | 4.453 | 137,505 |
| PrinczArray | 512 | 100 | 26,410 | 25,774-26,641 | 4.232 | 16,099 |
| CommandPool | 8192 | 1 | 631 | 599-642 | 1.794 | 2,066 |
| Princz | 8192 | 1 | 633 | 601-654 | 1.846 | 3,963 |
| PrinczArray | 8192 | 1 | 608 | 577-628 | 1.850 | 2,560 |
| CommandPool | 8192 | 100 | 8,215 | 8,058-8,303 | 13.047 | 15,461 |
| Princz | 8192 | 100 | 12,457 | 11,549-13,056 | 9.183 | 137,309 |
| PrinczArray | 8192 | 100 | 7,666 | 7,551-7,795 | 14.215 | 15,965 |

## copy-candidate

Raw evidence: [samples](../../benchmarks/Outbox.Comparisons/results/copy-candidate/samples.json), [environment/correctness](../../benchmarks/Outbox.Comparisons/results/copy-candidate/environment.json).

| Library | JSON bytes | Batch | msg/s median | sample min-max msg/s | p95 ms median | allocated B/op median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Princz | 512 | 1 | 550 | 415-597 | 2.228 | 4,591 |
| PrinczArray | 512 | 1 | 501 | 362-572 | 2.636 | 3,146 |
| PrinczCopy | 512 | 1 | 450 | 337-499 | 2.634 | 3,810 |
| Princz | 512 | 100 | 24,670 | 16,982-24,876 | 4.820 | 137,513 |
| PrinczArray | 512 | 100 | 24,463 | 19,157-25,508 | 4.752 | 16,093 |
| PrinczCopy | 512 | 100 | 24,585 | 23,591-26,111 | 4.477 | 17,021 |
| Princz | 8192 | 1 | 614 | 555-623 | 1.905 | 3,958 |
| PrinczArray | 8192 | 1 | 557 | 542-593 | 2.037 | 2,574 |
| PrinczCopy | 8192 | 1 | 518 | 488-527 | 2.270 | 3,431 |
| Princz | 8192 | 100 | 10,397 | 10,180-11,221 | 12.416 | 137,314 |
| PrinczArray | 8192 | 100 | 7,471 | 6,654-8,061 | 15.011 | 15,974 |
| PrinczCopy | 8192 | 100 | 8,486 | 7,927-9,125 | 13.519 | 16,910 |

## producer-final

Raw evidence: [samples](../../benchmarks/Outbox.Comparisons/results/producer-final/samples.json), [environment/correctness](../../benchmarks/Outbox.Comparisons/results/producer-final/environment.json).

| Library | JSON bytes | Batch | msg/s median | sample min-max msg/s | p95 ms median | allocated B/op median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| CommandPool | 512 | 1 | 654 | 639-673 | 1.788 | 2,326 |
| EricksonLopez | 512 | 1 | 623 | 611-646 | 1.889 | 6,948 |
| MassTransit | 512 | 1 | 326 | 314-347 | 3.281 | 121,193 |
| Princz | 512 | 1 | 673 | 659-680 | 1.714 | 4,592 |
| PrinczArray | 512 | 1 | 634 | 614-643 | 1.722 | 3,150 |
| PrinczCopy | 512 | 1 | 538 | 463-560 | 2.005 | 3,786 |
| PrinczV2 | 512 | 1 | 665 | 656-694 | 1.752 | 3,646 |
| SlimMessageBus | 512 | 1 | 652 | 620-658 | 1.655 | 9,462 |
| Wolverine | 512 | 1 | 651 | 645-675 | 1.683 | 11,251 |
| CommandPool | 512 | 100 | 29,255 | 28,606-30,949 | 3.989 | 15,521 |
| EricksonLopez | 512 | 100 | 25,803 | 24,808-26,224 | 4.232 | 93,539 |
| MassTransit | 512 | 100 | 8,380 | 8,015-8,811 | 13.684 | 3,616,963 |
| Princz | 512 | 100 | 27,792 | 26,125-28,064 | 4.146 | 137,378 |
| PrinczArray | 512 | 100 | 28,092 | 27,456-29,534 | 3.862 | 16,020 |
| PrinczCopy | 512 | 100 | 28,217 | 27,110-28,833 | 3.946 | 17,064 |
| PrinczV2 | 512 | 100 | 27,346 | 27,244-27,991 | 4.021 | 45,163 |
| SlimMessageBus | 512 | 100 | 2,550 | 2,450-2,581 | 41.078 | 578,992 |
| Wolverine | 512 | 100 | 31,168 | 30,822-31,631 | 3.790 | 748,280 |
| CommandPool | 8192 | 1 | 611 | 551-632 | 1.785 | 2,094 |
| EricksonLopez | 8192 | 1 | 616 | 580-643 | 1.698 | 14,038 |
| MassTransit | 8192 | 1 | 380 | 377-384 | 3.018 | 130,076 |
| Princz | 8192 | 1 | 664 | 602-680 | 1.596 | 3,940 |
| PrinczArray | 8192 | 1 | 603 | 587-630 | 2.008 | 2,551 |
| PrinczCopy | 8192 | 1 | 531 | 516-539 | 2.092 | 3,450 |
| PrinczV2 | 8192 | 1 | 645 | 622-677 | 1.833 | 2,972 |
| SlimMessageBus | 8192 | 1 | 628 | 607-651 | 1.742 | 16,427 |
| Wolverine | 8192 | 1 | 616 | 606-654 | 1.878 | 33,463 |
| CommandPool | 8192 | 100 | 7,409 | 4,573-8,707 | 15.633 | 15,461 |
| EricksonLopez | 8192 | 100 | 7,168 | 3,504-7,233 | 15.363 | 861,497 |
| MassTransit | 8192 | 100 | 3,960 | 2,609-4,180 | 31.906 | 5,164,089 |
| Princz | 8192 | 100 | 10,795 | 6,108-11,400 | 11.182 | 137,314 |
| PrinczArray | 8192 | 100 | 7,845 | 1,920-8,408 | 15.339 | 15,977 |
| PrinczCopy | 8192 | 100 | 8,969 | 4,750-9,057 | 12.408 | 16,923 |
| PrinczV2 | 8192 | 100 | 11,047 | 5,969-11,606 | 10.964 | 45,276 |
| SlimMessageBus | 8192 | 100 | 2,007 | 1,569-2,040 | 51.947 | 1,346,956 |
| Wolverine | 8192 | 100 | 8,073 | 4,670-8,845 | 13.615 | 3,052,397 |

## broker-isolated

Raw evidence: [samples](../../benchmarks/Outbox.Comparisons/results/broker-isolated/samples.json), [environment/correctness](../../benchmarks/Outbox.Comparisons/results/broker-isolated/environment.json).

| Library | JSON bytes | Batch | msg/s median | sample min-max msg/s | p95 ms median | allocated B/op median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| EricksonLopez | 512 | 1 | 158 | 145-165 | 6.674 | 43,379 |
| MassTransit | 512 | 1 | 78 | 73-81 | 19.687 | 455,372 |
| Princz | 512 | 1 | 177 | 170-194 | 6.369 | 37,498 |
| PrinczCommandPool | 512 | 1 | 180 | 175-187 | 6.133 | 33,309 |
| PrinczCopy | 512 | 1 | 181 | 177-184 | 5.997 | 34,227 |
| SlimMessageBus | 512 | 1 | 164 | 133-176 | 6.785 | 43,557 |
| Wolverine | 512 | 1 | 223 | 220-225 | 4.837 | 47,305 |
| EricksonLopez | 512 | 100 | 742 | 726-776 | 146.075 | 2,870,038 |
| MassTransit | 512 | 100 | 634 | 615-650 | 171.431 | 10,124,257 |
| Princz | 512 | 100 | 788 | 756-800 | 133.177 | 2,827,404 |
| PrinczCommandPool | 512 | 100 | 782 | 776-787 | 133.131 | 2,825,720 |
| PrinczCopy | 512 | 100 | 791 | 787-798 | 130.686 | 2,706,766 |
| SlimMessageBus | 512 | 100 | 585 | 537-590 | 183.785 | 3,367,008 |
| Wolverine | 512 | 100 | 797 | 759-819 | 132.708 | 3,721,661 |
| EricksonLopez | 8192 | 1 | 161 | 151-163 | 6.774 | 120,813 |
| MassTransit | 8192 | 1 | 74 | 66-88 | 20.382 | 557,899 |
| Princz | 8192 | 1 | 196 | 195-205 | 5.464 | 96,542 |
| PrinczCommandPool | 8192 | 1 | 180 | 170-185 | 6.696 | 95,202 |
| PrinczCopy | 8192 | 1 | 182 | 180-189 | 5.681 | 96,058 |
| SlimMessageBus | 8192 | 1 | 186 | 164-190 | 5.884 | 120,966 |
| Wolverine | 8192 | 1 | 223 | 220-230 | 4.854 | 147,415 |
| EricksonLopez | 8192 | 100 | 745 | 714-773 | 145.380 | 10,563,353 |
| MassTransit | 8192 | 100 | 713 | 685-718 | 153.106 | 20,101,939 |
| Princz | 8192 | 100 | 901 | 886-902 | 118.381 | 9,096,333 |
| PrinczCommandPool | 8192 | 100 | 880 | 864-904 | 124.941 | 8,995,382 |
| PrinczCopy | 8192 | 100 | 823 | 800-844 | 133.657 | 8,871,256 |
| SlimMessageBus | 8192 | 100 | 633 | 619-653 | 169.527 | 11,056,123 |
| Wolverine | 8192 | 100 | 832 | 826-868 | 130.341 | 13,715,560 |

## broker-final

Raw evidence: [samples](../../benchmarks/Outbox.Comparisons/results/broker-final/samples.json), [environment/correctness](../../benchmarks/Outbox.Comparisons/results/broker-final/environment.json).

| Library | JSON bytes | Batch | msg/s median | sample min-max msg/s | p95 ms median | allocated B/op median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| EricksonLopez | 512 | 1 | 174 | 174-176 | 6.022 | 43,392 |
| MassTransit | 512 | 1 | 70 | 67-78 | 22.169 | 459,722 |
| Princz | 512 | 1 | 179 | 169-182 | 6.079 | 36,539 |
| PrinczCommandPool | 512 | 1 | 190 | 186-196 | 6.028 | 33,363 |
| PrinczCopy | 512 | 1 | 175 | 174-176 | 6.191 | 33,667 |
| SlimMessageBus | 512 | 1 | 189 | 184-191 | 5.782 | 43,566 |
| Wolverine | 512 | 1 | 230 | 225-232 | 4.687 | 47,290 |
| EricksonLopez | 512 | 100 | 824 | 818-831 | 124.732 | 2,869,809 |
| MassTransit | 512 | 100 | 672 | 660-677 | 155.067 | 10,088,842 |
| Princz | 512 | 100 | 818 | 783-829 | 127.111 | 2,833,162 |
| PrinczCommandPool | 512 | 100 | 828 | 823-836 | 124.202 | 2,825,838 |
| PrinczCopy | 512 | 100 | 830 | 825-833 | 124.157 | 2,706,570 |
| SlimMessageBus | 512 | 100 | 626 | 624-633 | 163.959 | 3,367,047 |
| Wolverine | 512 | 100 | 844 | 841-856 | 121.998 | 3,721,941 |
| EricksonLopez | 8192 | 1 | 182 | 179-184 | 5.808 | 120,820 |
| MassTransit | 8192 | 1 | 75 | 73-88 | 19.430 | 551,793 |
| Princz | 8192 | 1 | 195 | 192-195 | 5.590 | 96,004 |
| PrinczCommandPool | 8192 | 1 | 205 | 199-207 | 5.161 | 95,219 |
| PrinczCopy | 8192 | 1 | 181 | 178-185 | 6.024 | 95,484 |
| SlimMessageBus | 8192 | 1 | 198 | 196-199 | 5.442 | 120,948 |
| Wolverine | 8192 | 1 | 241 | 238-243 | 4.565 | 147,381 |
| EricksonLopez | 8192 | 100 | 824 | 814-826 | 127.047 | 10,565,867 |
| MassTransit | 8192 | 100 | 725 | 713-731 | 150.882 | 20,110,528 |
| Princz | 8192 | 100 | 920 | 915-927 | 114.938 | 8,996,157 |
| PrinczCommandPool | 8192 | 100 | 932 | 927-939 | 113.134 | 8,991,604 |
| PrinczCopy | 8192 | 100 | 895 | 891-908 | 115.495 | 8,874,528 |
| SlimMessageBus | 8192 | 100 | 634 | 632-647 | 166.892 | 11,058,116 |
| Wolverine | 8192 | 100 | 902 | 896-910 | 116.750 | 13,716,563 |

## publishers-final

Raw evidence: [samples](../../benchmarks/Outbox.Comparisons/results/publishers-final/samples.json), [environment/correctness](../../benchmarks/Outbox.Comparisons/results/publishers-final/environment.json).

| Library | JSON bytes | Batch | msg/s median | sample min-max msg/s | p95 ms median | allocated B/op median |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| MassTransit-confirmed-envelope | 512 | 1 | 786 | 781-799 | 1.360 | 28,779 |
| RabbitMQ.Client-confirmed-raw | 512 | 1 | 2,077 | 2,046-2,347 | 0.561 | 4,806 |
| MassTransit-confirmed-envelope | 512 | 100 | 2,811 | 2,746-2,863 | 38.372 | 2,750,219 |
| RabbitMQ.Client-confirmed-raw | 512 | 100 | 7,408 | 7,057-7,560 | 13.981 | 354,790 |
| MassTransit-confirmed-envelope | 8192 | 1 | 1,023 | 938-1,046 | 1.079 | 90,094 |
| RabbitMQ.Client-confirmed-raw | 8192 | 1 | 1,663 | 1,586-1,773 | 0.672 | 20,222 |
| MassTransit-confirmed-envelope | 8192 | 100 | 3,760 | 3,643-3,877 | 28.291 | 8,847,896 |
| RabbitMQ.Client-confirmed-raw | 8192 | 100 | 5,149 | 4,974-5,359 | 25.062 | 1,896,154 |
| MassTransit-confirmed-envelope | 51200 | 1 | 897 | 792-930 | 1.383 | 435,833 |
| RabbitMQ.Client-confirmed-raw | 51200 | 1 | 1,380 | 1,363-1,443 | 0.816 | 106,468 |
| MassTransit-confirmed-envelope | 51200 | 100 | 2,545 | 2,497-2,550 | 42.376 | 43,283,954 |
| RabbitMQ.Client-confirmed-raw | 51200 | 100 | 3,113 | 2,559-3,291 | 37.207 | 10,514,146 |

## Separate-process retained-memory diagnostic

Each observation is a fresh process, one selected producer, 40 transactions in each input scenario and a full collection outside all performance runs. Includes runtime/provider/serializer/global pool caches; does not attribute native or server resources. Total warm managed heap and increase from pre-initialization are distinct from allocated B/op.

| Library | observations | warm managed heap median B | managed increase median B | private memory increase median B |
| --- | ---: | ---: | ---: | ---: |
| CommandPool | 3 | 5,266,680 | 4,704,568 | 30,224,384 |
| EricksonLopez | 3 | 1,072,496 | 510,384 | 21,078,016 |
| MassTransit | 3 | 3,610,808 | 3,048,696 | 41,242,624 |
| Princz | 3 | 4,986,784 | 4,424,680 | 34,492,416 |
| PrinczArray | 3 | 5,288,152 | 4,726,040 | 34,271,232 |
| PrinczCopy | 3 | 5,107,048 | 4,544,936 | 30,294,016 |
| PrinczV2 | 3 | 5,229,664 | 4,667,560 | 34,656,256 |
| SlimMessageBus | 3 | 799,960 | 237,840 | 27,725,824 |
| Wolverine | 3 | 1,229,792 | 667,688 | 31,457,280 |
