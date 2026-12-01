# Outbox library comparison

Throughput and p95 are medians of each cell's samples on a shared runner, so compare within this report. B/op is per transaction or batch, the lowest sample and then the highest. The lanes do not measure identical work and the libraries do not give the same guarantees, so no ratio against another library is shown: see each lane's `environment.json` and `benchmarks/Outbox.Comparisons/README.md`.

No regressions against the base commit.

## producer

| Library | JSON bytes | Batch | msg/s | min-max msg/s | p95 ms | B/op low-high | low vs base |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| CAP | 512 | 1 | 213 | 213-695 | 1.725 | 8,308-8,336 | +55 |
| CAP | 512 | 100 | 1,960 | 1,923-2,101 | 91.314 | 627,578-627,634 | +0 |
| CAP | 8192 | 1 | 621 | 188-629 | 1.731 | 23,716-23,752 | +18 |
| CAP | 8192 | 100 | 863 | 717-876 | 133.901 | 2,174,797-2,174,840 | +15 |
| EricksonLopez | 512 | 1 | 192 | 187-193 | 2.388 | 6,376-6,404 | +46 |
| EricksonLopez | 512 | 100 | 24,626 | 20,407-25,245 | 4.455 | 93,516-93,516 | +28 |
| EricksonLopez | 8192 | 1 | 601 | 593-602 | 1.762 | 14,001-14,020 | +0 |
| EricksonLopez | 8192 | 100 | 6,879 | 6,767-7,079 | 16.217 | 861,488-861,492 | +0 |
| MassTransit | 512 | 1 | 409 | 408-413 | 2.598 | 114,408-114,616 | +68 |
| MassTransit | 512 | 100 | 9,579 | 9,035-9,628 | 12.445 | 3,610,550-3,610,679 | +90 |
| MassTransit | 8192 | 1 | 393 | 388-395 | 2.725 | 129,871-130,127 | +22 |
| MassTransit | 8192 | 100 | 4,826 | 4,803-5,110 | 30.780 | 5,157,974-5,158,741 | -617 |
| Princz | 512 | 1 | 694 | 673-697 | 1.652 | 1,707-1,754 | +26 |
| Princz | 512 | 100 | 38,533 | 29,621-39,584 | 2.941 | 1,625-6,086 | -46 |
| Princz | 8192 | 1 | 672 | 670-672 | 1.516 | 1,653-1,671 | +37 |
| Princz | 8192 | 100 | 11,726 | 10,411-12,040 | 8.594 | 1,616-1,626 | -10 |
| PrinczArray | 512 | 1 | 667 | 659-671 | 1.584 | 1,959-1,978 | +9 |
| PrinczArray | 512 | 100 | 47,159 | 46,798-47,810 | 2.466 | 1,922-1,932 | -18 |
| PrinczArray | 8192 | 1 | 636 | 634-652 | 1.641 | 1,932-1,950 | +9 |
| PrinczArray | 8192 | 100 | 9,905 | 9,783-10,010 | 11.023 | 1,904-100,366 | +0 |
| PrinczArrayOneTrip | 512 | 1 | 828 | 426-828 | 1.260 | 1,624-1,687 | +0 |
| PrinczArrayOneTrip | 512 | 100 | 33,785 | 10,142-35,719 | 2.380 | 1,633-1,642 | +9 |
| PrinczArrayOneTrip | 8192 | 1 | 221 | 218-791 | 1.748 | 1,624-1,645 | +0 |
| PrinczArrayOneTrip | 8192 | 100 | 1,457 | 1,444-1,591 | 81.123 | 1,624-1,642 | +0 |
| PrinczCopy | 512 | 1 | 592 | 585-595 | 1.780 | 2,936-2,964 | +18 |
| PrinczCopy | 512 | 100 | 43,876 | 43,426-45,149 | 2.457 | 2,927-2,979 | -28 |
| PrinczCopy | 8192 | 1 | 537 | 413-544 | 2.247 | 2,955-3,074 | -28 |
| PrinczCopy | 8192 | 100 | 10,354 | 10,129-10,504 | 10.266 | 2,970-3,051 | +27 |
| PrinczOneTrip | 512 | 1 | 859 | 823-885 | 1.196 | 1,336-1,345 | +0 |
| PrinczOneTrip | 512 | 100 | 30,133 | 24,511-46,630 | 2.674 | 1,336-4,622 | -9 |
| PrinczOneTrip | 8192 | 1 | 831 | 411-839 | 1.277 | 1,336-1,345 | +0 |
| PrinczOneTrip | 8192 | 100 | 4,542 | 4,324-4,754 | 31.189 | 1,345-1,355 | +9 |
| SlimMessageBus | 512 | 1 | 668 | 403-679 | 1.718 | 8,682-8,719 | -18 |
| SlimMessageBus | 512 | 100 | 1,995 | 1,942-1,998 | 56.348 | 578,922-578,950 | +9 |
| SlimMessageBus | 8192 | 1 | 597 | 404-608 | 1.808 | 16,381-16,399 | +28 |
| SlimMessageBus | 8192 | 100 | 1,332 | 1,145-1,430 | 86.208 | 1,346,922-1,346,950 | -9 |
| Wolverine | 512 | 1 | 683 | 676-684 | 1.580 | 10,230-11,097 | +0 |
| Wolverine | 512 | 100 | 30,371 | 26,439-31,278 | 3.773 | 729,873-729,882 | +9 |
| Wolverine | 8192 | 1 | 625 | 615-635 | 1.833 | 33,252-33,279 | +18 |
| Wolverine | 8192 | 100 | 8,853 | 8,117-8,999 | 11.932 | 3,033,976-3,033,980 | +0 |
| Wolverine-native-publish | 512 | 1 | 674 | 669-683 | 1.577 | 11,485-11,531 | +64 |
| Wolverine-native-publish | 512 | 100 | 2,591 | 2,585-2,652 | 39.571 | 1,021,772-1,021,778 | +13 |
| Wolverine-native-publish | 8192 | 1 | 624 | 624-625 | 1.826 | 34,470-34,498 | +9 |
| Wolverine-native-publish | 8192 | 100 | 1,973 | 1,897-1,987 | 51.794 | 3,325,760-3,326,757 | +0 |
| Wolverine-native-publish-batched | 512 | 1 | 684 | 672-694 | 1.712 | 11,310-11,375 | -37 |
| Wolverine-native-publish-batched | 512 | 100 | 30,743 | 24,568-30,896 | 3.731 | 786,140-786,655 | +0 |
| Wolverine-native-publish-batched | 8192 | 1 | 627 | 624-629 | 1.865 | 34,341-34,369 | +0 |
| Wolverine-native-publish-batched | 8192 | 100 | 9,278 | 9,208-9,402 | 11.788 | 3,090,164-3,090,684 | +0 |
| Wolverine-native-store-batch | 512 | 1 | 786 | 784-790 | 1.448 | 9,324-9,849 | +0 |
| Wolverine-native-store-batch | 512 | 100 | 47,234 | 46,564-47,445 | 2.459 | 322,277-322,425 | +9 |
| Wolverine-native-store-batch | 8192 | 1 | 746 | 740-759 | 1.571 | 32,364-32,364 | +0 |
| Wolverine-native-store-batch | 8192 | 100 | 7,547 | 7,463-7,629 | 13.506 | 2,626,156-2,626,160 | -4 |

## read

| Library | JSON bytes | Batch | msg/s | min-max msg/s | p95 ms | B/op low-high | low vs base |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| EricksonLopez | 512 | 1 | 583 | 582-611 | 1.918 | 6,317-6,349 | +37 |
| EricksonLopez | 512 | 100 | 24,962 | 21,233-40,635 | 18.953 | 88,381-88,524 | +18 |
| EricksonLopez | 8192 | 1 | 280 | 247-599 | 21.357 | 13,946-14,057 | -18 |
| EricksonLopez | 8192 | 100 | 6,605 | 4,814-7,873 | 23.740 | 871,704-872,256 | +552 |
| MassTransit-replica | 512 | 1 | 342 | 328-345 | 3.418 | 118,566-118,646 | +57 |
| MassTransit-replica | 512 | 100 | 34,233 | 31,775-37,097 | 3.114 | 565,725-567,834 | -398 |
| MassTransit-replica | 8192 | 1 | 435 | 426-448 | 2.584 | 127,378-127,486 | -7 |
| MassTransit-replica | 8192 | 100 | 12,741 | 11,811-13,045 | 8.602 | 2,117,526-2,119,847 | -1,955 |
| Princz | 512 | 1 | 2,140 | 2,126-2,160 | 0.845 | 1,429-1,521 | +0 |
| Princz | 512 | 100 | 146,323 | 140,960-150,008 | 1.391 | 1,378-1,738 | -211 |
| Princz | 8192 | 1 | 1,816 | 1,737-1,856 | 0.906 | 1,166-1,212 | +70 |
| Princz | 8192 | 100 | 18,887 | 18,861-20,826 | 5.953 | 24,866-26,382 | -7,211 |
| Princz-asynccommit | 512 | 1 | 2,078 | 2,065-2,084 | 0.910 | 1,429-1,521 | -18 |
| Princz-asynccommit | 512 | 100 | 139,307 | 129,301-149,396 | 1.271 | 1,663-2,049 | +130 |
| Princz-asynccommit | 8192 | 1 | 1,775 | 1,732-1,802 | 1.091 | 1,070-1,165 | -123 |
| Princz-asynccommit | 8192 | 100 | 18,330 | 16,972-19,336 | 7.714 | 23,943-28,171 | -2,309 |
| Princz-delete | 512 | 1 | 2,196 | 2,083-2,271 | 0.884 | 1,466-1,551 | -37 |
| Princz-delete | 512 | 100 | 146,722 | 142,414-155,807 | 1.120 | 1,456-2,094 | -228 |
| Princz-delete | 8192 | 1 | 1,808 | 1,742-1,904 | 0.916 | 1,154-1,212 | +66 |
| Princz-delete | 8192 | 100 | 18,848 | 18,067-18,995 | 8.104 | 25,598-27,291 | -6,483 |
| Princz-deleteinline | 512 | 1 | 2,158 | 2,058-2,211 | 0.799 | 1,466-1,576 | -4 |
| Princz-deleteinline | 512 | 100 | 144,770 | 142,167-145,877 | 1.188 | 1,692-1,858 | +283 |
| Princz-deleteinline | 8192 | 1 | 1,751 | 1,705-1,875 | 0.948 | 1,146-1,403 | +105 |
| Princz-deleteinline | 8192 | 100 | 18,950 | 17,577-19,549 | 6.731 | 25,488-28,078 | -6,691 |
| Princz-plainsource | 512 | 1 | 2,145 | 2,035-2,196 | 0.611 | 1,574-1,598 | +18 |
| Princz-plainsource | 512 | 100 | 144,928 | 143,872-153,313 | 0.794 | 1,641-2,018 | +328 |
| Princz-plainsource | 8192 | 1 | 1,827 | 1,729-1,834 | 0.651 | 1,171-1,255 | +47 |
| Princz-plainsource | 8192 | 100 | 17,246 | 16,484-19,896 | 6.877 | 24,363-27,997 | +573 |
| Princz-readbuffer | 512 | 1 | 2,186 | 2,044-2,200 | 0.907 | 1,472-1,514 | -12 |
| Princz-readbuffer | 512 | 100 | 137,775 | 118,203-141,161 | 1.437 | 1,626-2,230 | -86 |
| Princz-readbuffer | 8192 | 1 | 1,709 | 1,648-1,738 | 1.065 | 1,212-1,372 | +142 |
| Princz-readbuffer | 8192 | 100 | 15,094 | 14,767-15,478 | 8.928 | 28,971-31,218 | +2,348 |
| Princz-split | 512 | 1 | 1,974 | 1,938-2,020 | 1.092 | 1,496-1,521 | +12 |
| Princz-split | 512 | 100 | 124,196 | 114,432-125,182 | 1.303 | 1,881-2,086 | -320 |
| Princz-split | 8192 | 1 | 1,752 | 1,643-1,760 | 1.211 | 853-949 | -18 |
| Princz-split | 8192 | 100 | 16,729 | 16,292-18,245 | 7.922 | 26,722-30,103 | -6,442 |
| SlimMessageBus | 512 | 1 | 681 | 657-709 | 1.576 | 5,590-5,699 | +38 |
| SlimMessageBus | 512 | 100 | 42,386 | 25,200-45,535 | 2.572 | 100,343-100,380 | +40 |
| SlimMessageBus | 8192 | 1 | 708 | 694-713 | 1.564 | 13,237-13,362 | +18 |
| SlimMessageBus | 8192 | 100 | 8,341 | 4,697-14,440 | 62.193 | 877,574-878,310 | -276 |
| Wolverine | 512 | 1 | 1,745 | 1,729-1,768 | 0.616 | 6,622-6,678 | +55 |
| Wolverine | 512 | 100 | 134,145 | 109,345-136,689 | 0.863 | 283,762-283,922 | -30 |
| Wolverine | 8192 | 1 | 1,615 | 1,600-1,636 | 0.669 | 21,852-21,966 | +8 |
| Wolverine | 8192 | 100 | 18,870 | 17,916-19,976 | 6.323 | 1,828,946-1,829,099 | +61 |
| Wolverine-asynccommit | 512 | 1 | 1,626 | 1,607-1,712 | 0.958 | 6,507-6,587 | +49 |
| Wolverine-asynccommit | 512 | 100 | 113,241 | 108,092-126,352 | 1.234 | 283,838-284,052 | +37 |
| Wolverine-asynccommit | 8192 | 1 | 1,512 | 1,450-1,526 | 1.082 | 21,768-21,878 | +0 |
| Wolverine-asynccommit | 8192 | 100 | 20,051 | 18,573-20,157 | 6.207 | 1,828,850-1,829,285 | -2,098 |

## complete

| Library | JSON bytes | Batch | msg/s | min-max msg/s | p95 ms | B/op low-high | low vs base |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| EricksonLopez | 512 | 1 | 717 | 716-760 | 1.501 | 4,312-4,466 | +0 |
| EricksonLopez | 512 | 100 | 64,381 | 64,018-68,692 | 1.919 | 3,444-5,026 | -55 |
| EricksonLopez | 8192 | 1 | 785 | 759-801 | 1.368 | 3,426-3,499 | -18 |
| EricksonLopez | 8192 | 100 | 35,252 | 20,676-37,198 | 3.394 | 3,481-3,499 | +55 |
| MassTransit-replica | 512 | 1 | 396 | 392-416 | 2.757 | 29,760-29,760 | +0 |
| MassTransit-replica | 512 | 100 | 13,853 | 12,523-19,041 | 23.938 | 1,182,248-1,187,288 | +0 |
| MassTransit-replica | 8192 | 1 | 467 | 462-470 | 2.340 | 27,755-27,784 | -29 |
| MassTransit-replica | 8192 | 100 | 6,493 | 5,119-9,492 | 53.086 | 1,182,248-1,182,248 | +0 |
| Princz | 512 | 1 | 848 | 829-851 | 1.354 | 1,200-1,200 | +0 |
| Princz | 512 | 100 | 71,107 | 29,503-72,424 | 1.524 | 768-781 | +0 |
| Princz | 8192 | 1 | 297 | 285-925 | 23.711 | 768-768 | +0 |
| Princz | 8192 | 100 | 75,100 | 73,905-75,440 | 1.484 | 768-768 | +0 |
| Princz-asynccommit | 512 | 1 | 2,057 | 1,970-2,075 | 0.623 | 1,200-1,200 | +0 |
| Princz-asynccommit | 512 | 100 | 137,289 | 131,784-140,211 | 0.859 | 768-768 | +0 |
| Princz-asynccommit | 8192 | 1 | 2,179 | 2,166-2,259 | 0.602 | 768-768 | +0 |
| Princz-asynccommit | 8192 | 100 | 140,221 | 138,188-145,315 | 0.847 | 768-781 | +0 |
| Princz-delete | 512 | 1 | 873 | 871-877 | 1.252 | 1,200-1,200 | +0 |
| Princz-delete | 512 | 100 | 85,102 | 83,328-90,033 | 1.313 | 768-768 | +0 |
| Princz-delete | 8192 | 1 | 331 | 328-936 | 20.585 | 768-768 | +0 |
| Princz-delete | 8192 | 100 | 40,789 | 33,000-42,117 | 3.003 | 768-781 | +0 |
| Princz-deleteinline | 512 | 1 | 857 | 828-877 | 1.313 | 1,200-1,246 | +0 |
| Princz-deleteinline | 512 | 100 | 28,494 | 28,196-88,651 | 24.691 | 768-1,554 | +0 |
| Princz-deleteinline | 8192 | 1 | 301 | 287-915 | 23.191 | 768-1,541 | +0 |
| Princz-deleteinline | 8192 | 100 | 72,332 | 26,142-73,920 | 1.504 | 768-768 | +0 |
| Princz-plainsource | 512 | 1 | 844 | 822-849 | 1.331 | 1,200-1,200 | +0 |
| Princz-plainsource | 512 | 100 | 68,314 | 26,796-69,943 | 1.958 | 768-781 | +0 |
| Princz-plainsource | 8192 | 1 | 306 | 286-941 | 23.053 | 768-768 | +0 |
| Princz-plainsource | 8192 | 100 | 70,858 | 41,381-72,525 | 1.551 | 768-781 | +0 |
| Princz-readbuffer | 512 | 1 | 867 | 854-887 | 1.305 | 1,200-1,245 | +0 |
| Princz-readbuffer | 512 | 100 | 70,630 | 67,944-70,925 | 1.589 | 768-781 | +0 |
| Princz-readbuffer | 8192 | 1 | 868 | 328-897 | 1.316 | 768-768 | +0 |
| Princz-readbuffer | 8192 | 100 | 70,062 | 66,863-70,528 | 1.609 | 768-781 | +0 |
| Princz-split | 512 | 1 | 853 | 840-862 | 1.312 | 1,200-1,200 | +0 |
| Princz-split | 512 | 100 | 77,164 | 71,146-78,470 | 1.426 | 768-781 | +0 |
| Princz-split | 8192 | 1 | 912 | 866-931 | 1.215 | 768-768 | +0 |
| Princz-split | 8192 | 100 | 75,745 | 74,593-76,270 | 1.575 | 768-768 | +0 |
| SlimMessageBus | 512 | 1 | 848 | 841-876 | 1.285 | 2,440-2,458 | +0 |
| SlimMessageBus | 512 | 100 | 29,447 | 26,576-65,277 | 19.211 | 3,592-3,592 | +0 |
| SlimMessageBus | 8192 | 1 | 926 | 923-945 | 1.109 | 2,008-2,008 | +0 |
| SlimMessageBus | 8192 | 100 | 66,999 | 66,976-67,540 | 1.630 | 3,592-3,592 | +0 |
| Wolverine | 512 | 1 | 811 | 810-837 | 1.292 | 3,312-3,312 | +0 |
| Wolverine | 512 | 100 | 80,596 | 79,900-81,834 | 1.272 | 4,957-4,975 | -18 |
| Wolverine | 8192 | 1 | 345 | 276-875 | 18.808 | 2,599-2,654 | -18 |
| Wolverine | 8192 | 100 | 40,312 | 13,713-41,028 | 3.092 | 4,957-6,826 | -37 |
| Wolverine-asynccommit | 512 | 1 | 1,990 | 1,919-2,019 | 0.560 | 3,240-3,240 | +0 |
| Wolverine-asynccommit | 512 | 100 | 181,868 | 178,352-189,258 | 0.685 | 4,903-4,995 | +0 |
| Wolverine-asynccommit | 8192 | 1 | 2,080 | 1,959-2,192 | 0.614 | 2,564-2,619 | +18 |
| Wolverine-asynccommit | 8192 | 100 | 57,221 | 56,584-58,682 | 1.867 | 4,885-4,995 | -74 |

## process

| Library | JSON bytes | Batch | msg/s | min-max msg/s | p95 ms | B/op low-high | low vs base |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| EricksonLopez-manual-dispatcher | 512 | 100 | 14,778,034 | 14,647,293-14,843,843 | 0.007 | 960-960 | +0 |
| EricksonLopez-manual-dispatcher | 8192 | 100 | 10,015,223 | 9,983,926-10,190,771 | 0.011 | 960-960 | +0 |
| MassTransit-send-pipe | 512 | 100 | 205,606 | 176,621-209,440 | 0.580 | 1,117,672-1,117,672 | +0 |
| MassTransit-send-pipe | 8192 | 100 | 158,900 | 149,556-159,103 | 0.703 | 4,189,672-4,189,672 | +0 |
| Princz | 512 | 100 | 6,866,104 | 4,875,456-6,944,927 | 0.015 | 88-94 | +0 |
| Princz | 8192 | 100 | 3,926,188 | 3,878,871-3,958,985 | 0.026 | 88-88 | +0 |
| SlimMessageBus-replica | 512 | 100 | 1,411,150 | 1,405,454-1,436,103 | 0.075 | 118,400-118,400 | +0 |
| SlimMessageBus-replica | 8192 | 100 | 812,618 | 792,029-927,867 | 0.265 | 1,654,400-1,654,400 | +0 |
| Wolverine-envelope | 512 | 100 | 818,195 | 730,001-825,533 | 0.148 | 189,600-189,600 | +0 |
| Wolverine-envelope | 8192 | 100 | 1,884,865 | 1,881,825-1,921,883 | 0.110 | 957,600-957,600 | +0 |

## publishers

| Library | JSON bytes | Batch | msg/s | min-max msg/s | p95 ms | B/op low-high | low vs base |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 1 | 65 | 64-65 | 16.198 | 2,008-2,068 |  |
| Confluent.Kafka-confirmed-raw-batch-p16 | 512 | 100 | 919 | 916-919 | 110.127 | 192,088-192,178 |  |
| Confluent.Kafka-confirmed-raw-batch-p16 | 8192 | 1 | 64 | 64-65 | 16.116 | 9,688-9,708 |  |
| Confluent.Kafka-confirmed-raw-batch-p16 | 8192 | 100 | 921 | 918-921 | 110.327 | 960,110-960,758 |  |
| Confluent.Kafka-confirmed-raw-batch-p16 | 51200 | 1 | 66 | 66-67 | 15.946 | 52,696-52,696 |  |
| Confluent.Kafka-confirmed-raw-batch-p16 | 51200 | 100 | 928 | 927-930 | 109.320 | 5,261,022-5,261,067 |  |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 1 | 46 | 44-46 | 38.659 | 2,016-2,076 |  |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 512 | 100 | 724 | 706-726 | 175.747 | 192,888-192,930 |  |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8192 | 1 | 45 | 42-52 | 38.268 | 9,696-9,716 |  |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 8192 | 100 | 541 | 515-621 | 235.361 | 960,910-961,461 |  |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 1 | 40 | 36-46 | 71.284 | 52,704-52,749 |  |
| Confluent.Kafka-confirmed-raw-fsync-batch-p16 | 51200 | 100 | 327 | 293-926 | 376.398 | 5,261,822-5,261,867 |  |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 1 | 2,059 | 2,044-2,167 | 0.539 | 2,024-2,024 |  |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 512 | 100 | 16,309 | 16,243-16,739 | 6.833 | 193,708-193,846 |  |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 1 | 1,772 | 1,769-1,845 | 0.689 | 9,704-9,704 |  |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 8192 | 100 | 1,149 | 1,131-3,981 | 369.844 | 961,710-965,416 |  |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 1 | 1,169 | 1,124-1,189 | 0.974 | 52,712-52,712 |  |
| Confluent.Kafka-confirmed-raw-linger0-batch-p16 | 51200 | 100 | 1,227 | 1,146-2,236 | 421.585 | 5,262,622-5,262,645 |  |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 1 | 2,199 | 2,170-2,294 | 0.528 | 2,008-2,008 |  |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 512 | 100 | 17,322 | 16,002-18,045 | 6.809 | 195,346-195,350 |  |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 1 | 1,779 | 1,685-1,891 | 0.660 | 9,688-9,708 |  |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 8192 | 100 | 854 | 670-2,236 | 384.804 | 963,318-963,450 |  |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 1 | 1,215 | 1,159-1,252 | 1.042 | 52,696-52,718 |  |
| Confluent.Kafka-confirmed-raw-linger0-p16 | 51200 | 100 | 1,311 | 890-1,336 | 100.268 | 5,264,222-5,264,287 |  |
| Confluent.Kafka-confirmed-raw-p16 | 512 | 1 | 64 | 64-64 | 16.166 | 1,992-2,112 |  |
| Confluent.Kafka-confirmed-raw-p16 | 512 | 100 | 922 | 920-924 | 110.239 | 193,746-193,870 |  |
| Confluent.Kafka-confirmed-raw-p16 | 8192 | 1 | 65 | 64-66 | 16.087 | 9,672-9,672 |  |
| Confluent.Kafka-confirmed-raw-p16 | 8192 | 100 | 928 | 925-928 | 109.560 | 961,768-964,017 |  |
| Confluent.Kafka-confirmed-raw-p16 | 51200 | 1 | 65 | 65-66 | 15.827 | 52,680-52,680 |  |
| Confluent.Kafka-confirmed-raw-p16 | 51200 | 100 | 925 | 923-929 | 109.202 | 5,262,680-5,263,096 |  |
| Confluent.Kafka-confirmed-raw-p64 | 512 | 1 | 64 | 64-65 | 16.108 | 1,992-2,046 |  |
| Confluent.Kafka-confirmed-raw-p64 | 512 | 100 | 3,224 | 3,194-3,237 | 32.154 | 193,803-193,861 |  |
| Confluent.Kafka-confirmed-raw-p64 | 8192 | 1 | 65 | 65-65 | 16.048 | 9,672-9,694 |  |
| Confluent.Kafka-confirmed-raw-p64 | 8192 | 100 | 3,225 | 3,207-3,243 | 31.893 | 961,768-961,848 |  |
| Confluent.Kafka-confirmed-raw-p64 | 51200 | 1 | 66 | 66-66 | 16.053 | 52,680-52,700 |  |
| Confluent.Kafka-confirmed-raw-p64 | 51200 | 100 | 1,219 | 1,096-1,832 | 409.451 | 5,262,680-5,262,818 |  |
| Dekaf-confirmed-raw-batch-p16 | 512 | 1 | 2,418 | 2,341-2,479 | 0.489 | 1,672-1,784 |  |
| Dekaf-confirmed-raw-batch-p16 | 512 | 100 | 15,328 | 15,246-15,395 | 6.734 | 150,109-150,196 |  |
| Dekaf-confirmed-raw-batch-p16 | 8192 | 1 | 1,869 | 1,795-1,920 | 0.623 | 9,352-9,464 |  |
| Dekaf-confirmed-raw-batch-p16 | 8192 | 100 | 9,455 | 9,379-9,457 | 11.011 | 918,107-918,252 |  |
| Dekaf-confirmed-raw-batch-p16 | 51200 | 1 | 1,280 | 1,274-1,322 | 0.872 | 52,360-52,472 |  |
| Dekaf-confirmed-raw-batch-p16 | 51200 | 100 | 2,817 | 2,603-2,859 | 36.255 | 5,219,230-5,219,678 |  |
| Dekaf-confirmed-raw-linger5-batch-p16 | 512 | 1 | 2,099 | 2,079-2,217 | 0.517 | 1,800-2,044 |  |
| Dekaf-confirmed-raw-linger5-batch-p16 | 512 | 100 | 25,751 | 25,720-29,158 | 6.517 | 146,118-146,296 |  |
| Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 1 | 1,769 | 1,719-2,025 | 0.662 | 9,424-9,592 |  |
| Dekaf-confirmed-raw-linger5-batch-p16 | 8192 | 100 | 12,749 | 2,297-12,857 | 8.331 | 914,118-914,138 |  |
| Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 1 | 1,308 | 1,287-1,312 | 0.955 | 52,376-52,620 |  |
| Dekaf-confirmed-raw-linger5-batch-p16 | 51200 | 100 | 2,686 | 1,903-2,731 | 54.596 | 5,215,042-5,215,350 |  |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 512 | 1 | 395 | 382-407 | 3.552 | 1,704-1,836 |  |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 512 | 100 | 4,397 | 4,209-4,495 | 25.111 | 147,716-147,808 |  |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 1 | 289 | 288-305 | 4.072 | 9,384-9,496 |  |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 8192 | 100 | 3,547 | 3,493-3,591 | 29.300 | 915,718-915,946 |  |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 1 | 168 | 154-274 | 26.497 | 52,392-52,524 |  |
| Dekaf-confirmed-raw-linger5-fsync-batch-p16 | 51200 | 100 | 966 | 961-971 | 119.513 | 5,216,666-5,216,942 |  |
| Dekaf-confirmed-raw-linger5-p16 | 512 | 1 | 2,294 | 2,190-2,311 | 0.508 | 1,670-1,792 |  |
| Dekaf-confirmed-raw-linger5-p16 | 512 | 100 | 1,070 | 1,067-1,073 | 95.116 | 180,660-181,506 |  |
| Dekaf-confirmed-raw-linger5-p16 | 8192 | 1 | 1,662 | 1,651-1,821 | 0.691 | 9,380-12,408 |  |
| Dekaf-confirmed-raw-linger5-p16 | 8192 | 100 | 1,074 | 1,074-1,077 | 94.290 | 950,114-950,570 |  |
| Dekaf-confirmed-raw-linger5-p16 | 51200 | 1 | 1,265 | 1,247-1,328 | 0.913 | 52,480-52,612 |  |
| Dekaf-confirmed-raw-linger5-p16 | 51200 | 100 | 1,082 | 1,079-1,085 | 95.107 | 5,251,534-6,089,706 |  |
| Dekaf-confirmed-raw-p16 | 512 | 1 | 2,153 | 2,057-2,210 | 0.498 | 1,664-1,776 |  |
| Dekaf-confirmed-raw-p16 | 512 | 100 | 15,469 | 14,335-16,162 | 6.869 | 173,666-175,720 |  |
| Dekaf-confirmed-raw-p16 | 8192 | 1 | 1,732 | 1,714-1,834 | 0.650 | 9,344-9,680 |  |
| Dekaf-confirmed-raw-p16 | 8192 | 100 | 3,940 | 3,804-6,954 | 41.328 | 946,394-947,779 |  |
| Dekaf-confirmed-raw-p16 | 51200 | 1 | 1,176 | 1,137-1,233 | 0.964 | 52,352-52,374 |  |
| Dekaf-confirmed-raw-p16 | 51200 | 100 | 1,416 | 1,226-1,444 | 92.025 | 5,251,185-6,095,474 |  |
| Dekaf-confirmed-raw-p64 | 512 | 1 | 2,247 | 2,246-2,273 | 0.535 | 1,776-1,888 |  |
| Dekaf-confirmed-raw-p64 | 512 | 100 | 41,343 | 30,112-47,510 | 4.762 | 187,414-188,095 |  |
| Dekaf-confirmed-raw-p64 | 8192 | 1 | 1,823 | 1,756-1,840 | 0.623 | 9,456-9,568 |  |
| Dekaf-confirmed-raw-p64 | 8192 | 100 | 7,907 | 7,242-8,656 | 28.085 | 956,645-956,898 |  |
| Dekaf-confirmed-raw-p64 | 51200 | 1 | 1,221 | 1,220-1,323 | 0.965 | 52,372-52,464 |  |
| Dekaf-confirmed-raw-p64 | 51200 | 100 | 3,204 | 1,540-3,911 | 40.852 | 5,253,516-5,254,425 |  |
| MassTransit-confirmed-envelope-p4 | 512 | 1 | 876 | 832-895 | 1.452 | 27,440-30,880 |  |
| MassTransit-confirmed-envelope-p4 | 512 | 100 | 2,859 | 2,825-3,035 | 37.493 | 2,689,543-2,701,840 |  |
| MassTransit-confirmed-envelope-p4 | 8192 | 1 | 1,191 | 1,174-1,203 | 0.894 | 88,478-88,511 |  |
| MassTransit-confirmed-envelope-p4 | 8192 | 100 | 4,327 | 4,061-4,379 | 24.797 | 8,827,546-8,828,195 |  |
| MassTransit-confirmed-envelope-p4 | 51200 | 1 | 1,001 | 883-1,041 | 1.264 | 432,542-434,186 |  |
| MassTransit-confirmed-envelope-p4 | 51200 | 100 | 2,436 | 2,433-2,455 | 43.461 | 43,249,459-43,280,562 |  |
| NATS.JetStream-confirmed-raw-batch-p16 | 512 | 1 | 2,386 | 2,348-2,386 | 0.491 | 4,720-4,800 |  |
| NATS.JetStream-confirmed-raw-batch-p16 | 512 | 100 | 27,138 | 23,604-28,459 | 4.112 | 450,629-451,188 |  |
| NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 1 | 1,968 | 1,956-2,038 | 0.588 | 12,424-12,552 |  |
| NATS.JetStream-confirmed-raw-batch-p16 | 8192 | 100 | 12,964 | 11,451-14,668 | 14.739 | 1,251,652-1,260,506 |  |
| NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 1 | 1,384 | 1,329-1,420 | 0.765 | 55,432-55,526 |  |
| NATS.JetStream-confirmed-raw-batch-p16 | 51200 | 100 | 2,450 | 1,293-2,716 | 60.627 | 5,600,635-5,603,522 |  |
| NATS.JetStream-confirmed-raw-p16 | 512 | 1 | 2,496 | 2,304-2,594 | 0.468 | 4,720-4,814 |  |
| NATS.JetStream-confirmed-raw-p16 | 512 | 100 | 28,443 | 27,335-28,491 | 3.802 | 464,498-466,625 |  |
| NATS.JetStream-confirmed-raw-p16 | 8192 | 1 | 1,980 | 1,886-2,050 | 0.552 | 12,424-12,518 |  |
| NATS.JetStream-confirmed-raw-p16 | 8192 | 100 | 13,106 | 11,786-13,960 | 10.769 | 1,252,903-1,257,512 |  |
| NATS.JetStream-confirmed-raw-p16 | 51200 | 1 | 1,385 | 1,385-1,397 | 0.840 | 55,526-55,621 |  |
| NATS.JetStream-confirmed-raw-p16 | 51200 | 100 | 2,330 | 1,383-2,346 | 65.358 | 5,600,401-5,602,320 |  |
| NATS.JetStream-confirmed-raw-p4 | 512 | 1 | 1,968 | 1,934-1,975 | 0.596 | 4,720-4,814 |  |
| NATS.JetStream-confirmed-raw-p4 | 512 | 100 | 8,883 | 8,608-8,886 | 11.778 | 448,806-450,136 |  |
| NATS.JetStream-confirmed-raw-p4 | 8192 | 1 | 1,893 | 1,707-2,025 | 0.575 | 12,400-12,426 |  |
| NATS.JetStream-confirmed-raw-p4 | 8192 | 100 | 6,387 | 6,112-6,517 | 18.332 | 1,223,232-1,223,819 |  |
| NATS.JetStream-confirmed-raw-p4 | 51200 | 1 | 1,327 | 1,312-1,374 | 0.916 | 55,432-55,546 |  |
| NATS.JetStream-confirmed-raw-p4 | 51200 | 100 | 2,670 | 2,342-2,745 | 56.108 | 5,555,341-5,558,358 |  |
| NATS.JetStream-confirmed-raw-p64 | 512 | 1 | 2,363 | 2,189-2,389 | 0.450 | 4,706-4,909 |  |
| NATS.JetStream-confirmed-raw-p64 | 512 | 100 | 58,995 | 53,240-61,629 | 1.927 | 479,314-480,241 |  |
| NATS.JetStream-confirmed-raw-p64 | 8192 | 1 | 2,049 | 1,990-2,161 | 0.520 | 12,424-12,518 |  |
| NATS.JetStream-confirmed-raw-p64 | 8192 | 100 | 8,348 | 2,093-8,664 | 38.882 | 1,300,221-1,302,058 |  |
| NATS.JetStream-confirmed-raw-p64 | 51200 | 1 | 1,406 | 1,310-1,409 | 0.881 | 55,526-58,046 |  |
| NATS.JetStream-confirmed-raw-p64 | 51200 | 100 | 2,802 | 2,668-2,810 | 49.478 | 5,627,022-5,627,268 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 1 | 2,249 | 2,248-2,339 | 0.497 | 4,258-4,535 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 512 | 100 | 23,748 | 23,399-24,343 | 4.759 | 355,553-356,304 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 1 | 2,119 | 2,083-2,182 | 0.519 | 11,938-12,135 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 8192 | 100 | 14,748 | 14,637-14,828 | 7.658 | 1,135,918-1,137,767 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 1 | 1,462 | 1,446-1,465 | 0.721 | 54,834-55,228 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p16 | 51200 | 100 | 3,681 | 3,609-3,760 | 30.023 | 5,473,934-5,476,438 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 1 | 2,415 | 2,360-2,474 | 0.457 | 4,160-4,437 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 512 | 100 | 45,998 | 45,088-46,581 | 3.043 | 357,167-358,082 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 1 | 1,979 | 1,961-2,033 | 0.583 | 12,037-12,218 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 8192 | 100 | 7,314 | 2,263-10,062 | 29.115 | 1,136,282-1,139,274 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 1 | 1,716 | 1,659-1,730 | 0.701 | 54,996-55,228 |  |
| RabbitMQ.AMQP.Client-confirmed-raw-p64 | 51200 | 100 | 966 | 771-1,102 | 437.112 | 5,460,649-5,465,055 |  |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 1 | 2,393 | 2,343-2,448 | 0.451 | 1,002-1,101 |  |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 512 | 100 | 22,893 | 18,053-23,293 | 5.011 | 74,551-74,764 |  |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 1 | 2,083 | 2,037-2,134 | 0.533 | 1,173-1,414 |  |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 8192 | 100 | 10,519 | 9,410-11,186 | 15.469 | 78,689-79,364 |  |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 1 | 1,460 | 1,431-1,480 | 0.866 | 1,311-2,526 |  |
| RabbitMQ.Client-confirmed-raw-batch-p16 | 51200 | 100 | 2,989 | 2,812-3,065 | 41.513 | 82,230-83,621 |  |
| RabbitMQ.Client-confirmed-raw-p16 | 512 | 1 | 2,297 | 2,283-2,333 | 0.575 | 1,044-1,104 |  |
| RabbitMQ.Client-confirmed-raw-p16 | 512 | 100 | 21,759 | 21,659-22,577 | 5.094 | 77,824-78,728 |  |
| RabbitMQ.Client-confirmed-raw-p16 | 8192 | 1 | 2,117 | 2,110-2,158 | 0.519 | 1,159-1,201 |  |
| RabbitMQ.Client-confirmed-raw-p16 | 8192 | 100 | 6,382 | 2,100-10,436 | 29.481 | 82,792-84,712 |  |
| RabbitMQ.Client-confirmed-raw-p16 | 51200 | 1 | 1,412 | 1,348-1,423 | 0.857 | 1,270-1,410 |  |
| RabbitMQ.Client-confirmed-raw-p16 | 51200 | 100 | 1,730 | 1,145-2,188 | 122.884 | 91,101-95,457 |  |
| RabbitMQ.Client-confirmed-raw-p4 | 512 | 1 | 2,500 | 2,413-2,579 | 0.433 | 966-1,086 |  |
| RabbitMQ.Client-confirmed-raw-p4 | 512 | 100 | 7,700 | 7,600-7,866 | 13.650 | 88,552-90,998 |  |
| RabbitMQ.Client-confirmed-raw-p4 | 8192 | 1 | 2,109 | 2,108-2,123 | 0.515 | 1,136-1,182 |  |
| RabbitMQ.Client-confirmed-raw-p4 | 8192 | 100 | 5,285 | 5,214-5,772 | 32.374 | 93,580-200,299 |  |
| RabbitMQ.Client-confirmed-raw-p4 | 51200 | 1 | 1,499 | 1,440-1,504 | 0.761 | 1,334-1,348 |  |
| RabbitMQ.Client-confirmed-raw-p4 | 51200 | 100 | 2,866 | 2,803-2,886 | 37.355 | 93,591-95,638 |  |
| RabbitMQ.Client-confirmed-raw-p64 | 512 | 1 | 2,440 | 2,424-2,502 | 0.455 | 984-1,082 |  |
| RabbitMQ.Client-confirmed-raw-p64 | 512 | 100 | 14,242 | 12,220-17,680 | 13.783 | 73,488-74,253 |  |
| RabbitMQ.Client-confirmed-raw-p64 | 8192 | 1 | 2,069 | 1,995-2,077 | 0.520 | 1,136-1,413 |  |
| RabbitMQ.Client-confirmed-raw-p64 | 8192 | 100 | 8,981 | 2,096-9,494 | 22.435 | 79,058-80,911 |  |
| RabbitMQ.Client-confirmed-raw-p64 | 51200 | 1 | 1,396 | 1,343-1,422 | 0.819 | 1,214-1,348 |  |
| RabbitMQ.Client-confirmed-raw-p64 | 51200 | 100 | 2,242 | 1,993-2,261 | 85.481 | 91,881-93,141 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 512 | 1 | 2,483 | 2,423-2,556 | 0.443 | 1,016-1,173 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 512 | 100 | 18,282 | 17,926-21,224 | 15.117 | 74,370-74,892 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 1 | 1,937 | 1,858-2,122 | 0.555 | 1,053-1,294 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 8192 | 100 | 10,006 | 7,923-10,737 | 17.045 | 78,590-80,557 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 1 | 1,212 | 1,197-1,218 | 0.991 | 1,200-2,428 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16 | 51200 | 100 | 2,751 | 1,266-2,926 | 57.450 | 87,697-88,469 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 1 | 2,451 | 2,431-2,458 | 0.438 | 1,016-1,196 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 512 | 100 | 20,831 | 17,000-20,851 | 5.347 | 77,862-77,910 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 1 | 2,098 | 2,088-2,152 | 0.524 | 1,191-1,288 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 8192 | 100 | 7,205 | 6,965-7,956 | 24.471 | 83,594-84,933 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 1 | 1,287 | 1,268-1,292 | 0.897 | 1,278-1,398 |  |
| RabbitMQ.Client-confirmed-raw-zerocopy-p16 | 51200 | 100 | 3,038 | 2,917-3,201 | 45.278 | 87,645-89,199 |  |

## endtoend

| Library | JSON bytes | Batch | msg/s | min-max msg/s | p95 ms | B/op low-high | low vs base |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| EricksonLopez | 512 | 1 | 246 | 244-249 | 4.318 | 35,963-36,107 |  |
| EricksonLopez | 512 | 100 | 881 | 872-882 | 115.830 | 2,773,546-2,773,609 |  |
| EricksonLopez | 8192 | 1 | 261 | 259-263 | 4.058 | 105,718-105,786 |  |
| EricksonLopez | 8192 | 100 | 959 | 957-970 | 111.094 | 9,701,046-9,701,360 |  |
| MassTransit | 512 | 1 | 145 | 143-149 | 7.394 | 214,166-230,102 |  |
| MassTransit | 512 | 100 | 648 | 645-656 | 159.005 | 6,623,318-6,666,573 |  |
| MassTransit | 8192 | 1 | 164 | 160-167 | 7.325 | 286,573-302,220 |  |
| MassTransit | 8192 | 100 | 748 | 746-751 | 140.817 | 15,054,565-15,067,827 |  |
| Princz | 512 | 1 | 356 | 108-357 | 3.697 | 28,558-28,718 |  |
| Princz | 512 | 100 | 813 | 813-849 | 147.555 | 2,683,916-2,684,165 |  |
| Princz | 8192 | 1 | 386 | 110-391 | 2.932 | 90,339-90,453 |  |
| Princz | 8192 | 100 | 1,044 | 1,020-1,048 | 99.670 | 8,850,062-8,852,475 |  |
| PrinczDispatcher-kafka-linger0-p16 | 512 | 1 | 489 | 486-491 | 2.504 | 3,562-3,686 |  |
| PrinczDispatcher-kafka-linger0-p16 | 512 | 100 | 14,140 | 13,174-14,175 | 8.687 | 196,030-196,212 |  |
| PrinczDispatcher-kafka-linger0-p16 | 8192 | 1 | 474 | 464-480 | 2.500 | 11,281-11,546 |  |
| PrinczDispatcher-kafka-linger0-p16 | 8192 | 100 | 6,576 | 6,399-6,588 | 16.289 | 987,274-989,540 |  |
| PrinczDispatcher-kafka-linger0-p16-batch | 512 | 1 | 488 | 461-490 | 2.524 | 3,559-3,751 |  |
| PrinczDispatcher-kafka-linger0-p16-batch | 512 | 100 | 12,347 | 11,980-12,377 | 8.966 | 194,322-194,699 |  |
| PrinczDispatcher-kafka-linger0-p16-batch | 8192 | 1 | 454 | 452-460 | 2.692 | 11,457-11,522 |  |
| PrinczDispatcher-kafka-linger0-p16-batch | 8192 | 100 | 1,537 | 764-1,560 | 379.731 | 983,567-987,882 |  |
| PrinczDispatcher-kafka-p16 | 512 | 1 | 55 | 48-58 | 26.726 | 3,527-3,601 |  |
| PrinczDispatcher-kafka-p16 | 512 | 100 | 855 | 835-869 | 123.755 | 194,345-194,457 |  |
| PrinczDispatcher-kafka-p16 | 8192 | 1 | 55 | 44-58 | 31.102 | 11,396-11,562 |  |
| PrinczDispatcher-kafka-p16 | 8192 | 100 | 810 | 768-815 | 146.325 | 985,189-986,826 |  |
| PrinczDispatcher-kafka-p16-batch | 512 | 1 | 75 | 75-76 | 14.385 | 3,580-3,717 |  |
| PrinczDispatcher-kafka-p16-batch | 512 | 100 | 947 | 934-949 | 106.972 | 192,750-192,885 |  |
| PrinczDispatcher-kafka-p16-batch | 8192 | 1 | 78 | 75-78 | 13.995 | 11,252-11,459 |  |
| PrinczDispatcher-kafka-p16-batch | 8192 | 100 | 861 | 857-865 | 118.020 | 983,736-986,230 |  |
| PrinczDispatcher-kafkadekaf-p16 | 512 | 1 | 492 | 487-499 | 2.487 | 3,250-3,596 |  |
| PrinczDispatcher-kafkadekaf-p16 | 512 | 100 | 12,179 | 12,164-12,273 | 8.694 | 178,866-179,680 |  |
| PrinczDispatcher-kafkadekaf-p16 | 8192 | 1 | 449 | 446-463 | 2.694 | 11,407-11,458 |  |
| PrinczDispatcher-kafkadekaf-p16 | 8192 | 100 | 2,557 | 1,530-3,379 | 85.787 | 974,583-974,981 |  |
| PrinczDispatcher-kafkadekaf-p16-batch | 512 | 1 | 510 | 493-515 | 2.410 | 3,420-3,578 |  |
| PrinczDispatcher-kafkadekaf-p16-batch | 512 | 100 | 11,886 | 11,736-11,907 | 9.183 | 153,443-153,662 |  |
| PrinczDispatcher-kafkadekaf-p16-batch | 8192 | 1 | 465 | 464-476 | 2.643 | 10,942-11,102 |  |
| PrinczDispatcher-kafkadekaf-p16-batch | 8192 | 100 | 3,511 | 3,367-4,185 | 45.306 | 944,942-946,410 |  |
| PrinczDispatcher-nats-p16 | 512 | 1 | 250 | 222-488 | 21.240 | 6,266-6,446 |  |
| PrinczDispatcher-nats-p16 | 512 | 100 | 12,138 | 11,291-13,411 | 28.989 | 465,425-466,001 |  |
| PrinczDispatcher-nats-p16 | 8192 | 1 | 459 | 227-467 | 2.641 | 14,318-14,414 |  |
| PrinczDispatcher-nats-p16 | 8192 | 100 | 4,659 | 4,602-4,719 | 25.814 | 1,276,900-1,282,662 |  |
| PrinczDispatcher-nats-p16-batch | 512 | 1 | 279 | 227-489 | 17.779 | 6,271-6,462 |  |
| PrinczDispatcher-nats-p16-batch | 512 | 100 | 11,823 | 8,168-17,246 | 30.809 | 451,286-451,290 |  |
| PrinczDispatcher-nats-p16-batch | 8192 | 1 | 440 | 208-445 | 2.794 | 14,194-14,322 |  |
| PrinczDispatcher-nats-p16-batch | 8192 | 100 | 5,041 | 1,812-5,325 | 33.858 | 1,277,450-1,277,618 |  |
| PrinczDispatcher-p16 | 512 | 1 | 506 | 478-510 | 2.495 | 2,669-2,793 |  |
| PrinczDispatcher-p16 | 512 | 100 | 15,330 | 12,525-15,696 | 7.543 | 79,674-80,637 |  |
| PrinczDispatcher-p16 | 8192 | 1 | 447 | 440-454 | 2.783 | 3,226-3,316 |  |
| PrinczDispatcher-p16 | 8192 | 100 | 5,039 | 4,628-6,273 | 36.586 | 106,587-109,443 |  |
| PrinczDispatcher-p16-batch | 512 | 1 | 499 | 490-500 | 2.484 | 2,582-2,670 |  |
| PrinczDispatcher-p16-batch | 512 | 100 | 15,961 | 12,680-16,074 | 7.080 | 75,675-76,534 |  |
| PrinczDispatcher-p16-batch | 8192 | 1 | 439 | 429-442 | 3.126 | 3,127-3,255 |  |
| PrinczDispatcher-p16-batch | 8192 | 100 | 4,463 | 4,456-4,638 | 34.646 | 106,790-108,072 |  |
| PrinczDispatcher-p16-deleteinline | 512 | 1 | 504 | 503-504 | 2.506 | 2,639-2,869 |  |
| PrinczDispatcher-p16-deleteinline | 512 | 100 | 15,817 | 10,222-16,053 | 6.798 | 79,743-80,197 |  |
| PrinczDispatcher-p16-deleteinline | 8192 | 1 | 473 | 467-477 | 2.632 | 3,091-3,234 |  |
| PrinczDispatcher-p16-deleteinline | 8192 | 100 | 5,026 | 3,247-5,192 | 24.028 | 107,262-110,172 |  |
| PrinczDispatcher-p4 | 512 | 1 | 495 | 489-507 | 2.639 | 2,614-2,688 |  |
| PrinczDispatcher-p4 | 512 | 100 | 6,681 | 6,650-6,738 | 16.012 | 90,031-90,671 |  |
| PrinczDispatcher-p4 | 8192 | 1 | 438 | 426-441 | 2.869 | 3,023-3,185 |  |
| PrinczDispatcher-p4 | 8192 | 100 | 3,877 | 3,473-3,905 | 32.053 | 125,202-129,855 |  |
| PrinczDispatcher-p64 | 512 | 1 | 484 | 480-494 | 2.583 | 2,582-2,670 |  |
| PrinczDispatcher-p64 | 512 | 100 | 24,283 | 9,607-25,348 | 4.812 | 76,194-76,692 |  |
| PrinczDispatcher-p64 | 8192 | 1 | 477 | 224-479 | 2.567 | 2,718-3,042 |  |
| PrinczDispatcher-p64 | 8192 | 100 | 4,311 | 3,647-4,350 | 43.161 | 104,737-106,578 |  |
| PrinczDispatcher-p64-asynccommit | 512 | 1 | 790 | 790-792 | 1.744 | 2,540-2,584 |  |
| PrinczDispatcher-p64-asynccommit | 512 | 100 | 26,446 | 26,415-26,644 | 4.272 | 75,903-76,714 |  |
| PrinczDispatcher-p64-asynccommit | 8192 | 1 | 668 | 660-677 | 1.958 | 2,995-3,088 |  |
| PrinczDispatcher-p64-asynccommit | 8192 | 100 | 5,782 | 5,428-6,561 | 23.973 | 108,934-111,726 |  |
| PrinczDispatcher-p64-batch | 512 | 1 | 508 | 232-509 | 2.481 | 2,601-2,690 |  |
| PrinczDispatcher-p64-batch | 512 | 100 | 15,303 | 14,627-24,916 | 19.574 | 73,774-74,870 |  |
| PrinczDispatcher-p64-batch | 8192 | 1 | 451 | 437-469 | 2.692 | 2,866-3,060 |  |
| PrinczDispatcher-p64-batch | 8192 | 100 | 6,112 | 6,064-6,628 | 22.672 | 101,760-103,566 |  |
| PrinczDispatcher-p64-delete | 512 | 1 | 504 | 502-520 | 2.491 | 2,582-2,719 |  |
| PrinczDispatcher-p64-delete | 512 | 100 | 26,480 | 25,812-26,771 | 4.344 | 76,158-76,765 |  |
| PrinczDispatcher-p64-delete | 8192 | 1 | 429 | 220-439 | 2.975 | 3,198-3,274 |  |
| PrinczDispatcher-p64-delete | 8192 | 100 | 4,353 | 4,339-4,666 | 31.212 | 105,370-107,180 |  |
| SlimMessageBus | 512 | 1 | 270 | 266-272 | 3.983 | 33,754-33,838 |  |
| SlimMessageBus | 512 | 100 | 882 | 877-892 | 114.346 | 2,785,479-2,785,599 |  |
| SlimMessageBus | 8192 | 1 | 298 | 290-301 | 3.551 | 103,569-103,629 |  |
| SlimMessageBus | 8192 | 100 | 1,029 | 1,025-1,041 | 103.825 | 9,705,722-9,706,382 |  |
| Wolverine | 512 | 1 | 358 | 357-359 | 2.866 | 35,499-35,534 |  |
| Wolverine | 512 | 100 | 891 | 890-893 | 115.693 | 2,970,480-2,970,694 |  |
| Wolverine | 8192 | 1 | 384 | 384-389 | 2.745 | 112,836-112,924 |  |
| Wolverine | 8192 | 100 | 1,036 | 1,027-1,045 | 104.380 | 10,658,263-10,663,197 |  |
| Wolverine-native | 512 | 1 | 126 | 124-780 | 67.901 | 7,518-7,582 |  |
| Wolverine-native | 512 | 100 | 305 | 304-312 | 379.880 | 717,878-720,866 |  |
| Wolverine-native | 8192 | 1 | 687 | 116-708 | 1.948 | 7,481-7,639 |  |
| Wolverine-native | 8192 | 100 | 318 | 310-673 | 392.761 | 725,626-728,788 |  |
| Wolverine-native-asynccommit | 512 | 1 | 1,934 | 1,784-1,983 | 0.764 | 7,474-7,623 |  |
| Wolverine-native-asynccommit | 512 | 100 | 2,177 | 2,174-2,198 | 47.069 | 711,886-713,028 |  |
| Wolverine-native-asynccommit | 8192 | 1 | 1,626 | 1,614-1,644 | 0.877 | 7,474-7,518 |  |
| Wolverine-native-asynccommit | 8192 | 100 | 1,967 | 1,944-1,967 | 52.515 | 719,614-719,848 |  |
| Wolverine-native-confirmed | 512 | 1 | 668 | 666-669 | 1.558 | 9,508-9,602 |  |
| Wolverine-native-confirmed | 512 | 100 | 2,373 | 2,337-2,397 | 42.865 | 438,689-439,135 |  |
| Wolverine-native-confirmed | 8192 | 1 | 625 | 625-634 | 1.721 | 9,494-9,513 |  |
| Wolverine-native-confirmed | 8192 | 100 | 2,181 | 2,164-2,183 | 47.256 | 438,745-441,649 |  |
| Wolverine-native-pass | 512 | 1 | 214 | 213-215 | 4.867 | 43,829-43,855 |  |
| Wolverine-native-pass | 512 | 100 | 2,173 | 2,104-2,190 | 47.608 | 724,485-724,549 |  |
| Wolverine-native-pass | 8192 | 1 | 204 | 203-204 | 5.054 | 59,746-59,910 |  |
| Wolverine-native-pass | 8192 | 100 | 1,840 | 1,823-1,874 | 63.106 | 2,269,674-2,271,130 |  |

## inbox-first

| Library | JSON bytes | Batch | msg/s | min-max msg/s | p95 ms | B/op low-high | low vs base |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| EricksonLopez-checker | 468 | 1 | 666 | 639-673 | 1.612 | 4,402-4,476 |  |
| MassTransit-consumer-inmemory | 468 | 1 | 60 | 59-61 | 17.374 | 329,163-329,717 |  |
| Princz-consumer-inmemory | 468 | 1 | 592 | 588-601 | 1.825 | 26,765-26,883 |  |
| Princz-repository | 468 | 1 | 670 | 667-672 | 1.539 | 2,237-2,276 |  |
| Wolverine-store | 468 | 1 | 389 | 363-397 | 2.868 | 13,937-14,016 |  |

## inbox-duplicate

| Library | JSON bytes | Batch | msg/s | min-max msg/s | p95 ms | B/op low-high | low vs base |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| EricksonLopez-checker | 468 | 1 | 1,244 | 1,242-1,269 | 0.892 | 4,476-4,494 |  |
| MassTransit-consumer-inmemory | 468 | 1 | 247 | 241-251 | 4.334 | 141,473-141,576 |  |
| Princz-consumer-inmemory | 468 | 1 | 1,506 | 1,420-1,519 | 0.748 | 26,588-26,762 |  |
| Princz-repository | 468 | 1 | 1,968 | 1,916-2,048 | 0.541 | 2,146-2,182 |  |
| Wolverine-store | 468 | 1 | 1,509 | 1,478-1,531 | 0.780 | 23,377-23,390 |  |

## read+complete

One rate for reading and completing the same rows: 1 / (1/read + 1/complete).

| Library | JSON bytes | Batch | msg/s |
| --- | ---: | ---: | ---: |
| EricksonLopez | 512 | 1 | 322 |
| EricksonLopez | 512 | 100 | 17,988 |
| EricksonLopez | 8192 | 1 | 207 |
| EricksonLopez | 8192 | 100 | 5,562 |
| MassTransit-replica | 512 | 1 | 183 |
| MassTransit-replica | 512 | 100 | 9,862 |
| MassTransit-replica | 8192 | 1 | 225 |
| MassTransit-replica | 8192 | 100 | 4,301 |
| Princz | 512 | 1 | 607 |
| Princz | 512 | 100 | 47,852 |
| Princz | 8192 | 1 | 255 |
| Princz | 8192 | 100 | 15,092 |
| Princz-asynccommit | 512 | 1 | 1,034 |
| Princz-asynccommit | 512 | 100 | 69,145 |
| Princz-asynccommit | 8192 | 1 | 978 |
| Princz-asynccommit | 8192 | 100 | 16,211 |
| Princz-delete | 512 | 1 | 625 |
| Princz-delete | 512 | 100 | 53,861 |
| Princz-delete | 8192 | 1 | 279 |
| Princz-delete | 8192 | 100 | 12,891 |
| Princz-deleteinline | 512 | 1 | 614 |
| Princz-deleteinline | 512 | 100 | 23,808 |
| Princz-deleteinline | 8192 | 1 | 257 |
| Princz-deleteinline | 8192 | 100 | 15,016 |
| Princz-plainsource | 512 | 1 | 606 |
| Princz-plainsource | 512 | 100 | 46,429 |
| Princz-plainsource | 8192 | 1 | 262 |
| Princz-plainsource | 8192 | 100 | 13,870 |
| Princz-readbuffer | 512 | 1 | 621 |
| Princz-readbuffer | 512 | 100 | 46,693 |
| Princz-readbuffer | 8192 | 1 | 576 |
| Princz-readbuffer | 8192 | 100 | 12,419 |
| Princz-split | 512 | 1 | 596 |
| Princz-split | 512 | 100 | 47,594 |
| Princz-split | 8192 | 1 | 600 |
| Princz-split | 8192 | 100 | 13,703 |
| SlimMessageBus | 512 | 1 | 378 |
| SlimMessageBus | 512 | 100 | 17,376 |
| SlimMessageBus | 8192 | 1 | 401 |
| SlimMessageBus | 8192 | 100 | 7,417 |
| Wolverine | 512 | 1 | 554 |
| Wolverine | 512 | 100 | 50,347 |
| Wolverine | 8192 | 1 | 284 |
| Wolverine | 8192 | 100 | 12,853 |
| Wolverine-asynccommit | 512 | 1 | 895 |
| Wolverine-asynccommit | 512 | 100 | 69,788 |
| Wolverine-asynccommit | 8192 | 1 | 875 |
| Wolverine-asynccommit | 8192 | 100 | 14,848 |
